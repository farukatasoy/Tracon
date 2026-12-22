using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Testing;
using TraconTestHost = Tracon.AspNetCore.FunctionalTests.Infrastructure.TraconTestHost;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The structured response validation seam's behavior on the HTTP surface
/// A dedicated <see cref="FakeModelProvider"/> is scripted per
/// test with an EXACT response text — the host's default "echo" provider
/// prefixes its reply with <c>"Echo: "</c>, which would itself break JSON
/// well-formedness and confuse what each test is actually proving.
/// </summary>
public sealed class StructuredResponseEndpointTests
{
    private static readonly Uri Run = new("/tracon/api/agents/structured-agent/run", UriKind.Relative);

    [Fact]
    public async Task Disabled_by_default_a_malformed_response_does_not_fail_the_run()
    {
        // No Tracon:StructuredResponse:Enabled configuration at all.
        await using var host = await StartAsync("not valid json", enabled: false);

        using var response = await PostBufferedAsync(host);

        response.EnsureSuccessStatusCode();

        var run = await SingleRunAsync(host);

        run.Status.ShouldBe(RunStatus.Completed);
        (await EventTypesAsync(host, run.Id)).ShouldNotContain("StructuredResponseRejected");
    }

    [Fact]
    public async Task Enabled_a_malformed_response_fails_the_run_with_the_structured_response_error_class()
    {
        await using var host = await StartAsync("not valid json at all");

        using var response = await PostBufferedAsync(host);

        // The model answered and the request was understood: the answer is not the structured response the agent asked for,
        // which is the caller's rule and not an upstream failure. 422, as for a loop that ends unsatisfied.
        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);

        var run = await SingleRunAsync(host);

        run.Status.ShouldBe(RunStatus.Failed);
        run.Error!.Type.ShouldBe("structured_response_invalid");
        run.Error.Class.ShouldBe(RunErrorClass.StructuredResponseInvalid);

        (await EventTypesAsync(host, run.Id)).ShouldContain("StructuredResponseRejected");
    }

    [Fact]
    public async Task Enabled_a_valid_response_completes_the_run_and_writes_no_event()
    {
        await using var host = await StartAsync("{\"answer\":42}");

        using var response = await PostBufferedAsync(host);

        response.EnsureSuccessStatusCode();

        var run = await SingleRunAsync(host);

        run.Status.ShouldBe(RunStatus.Completed);
        run.Error.ShouldBeNull();
        (await EventTypesAsync(host, run.Id)).ShouldNotContain("StructuredResponseRejected");
    }

    [Fact]
    public async Task A_throwing_consumer_validator_rejects_fail_closed()
    {
        // The response IS well formed JSON — only the consumer's own validator rejects it.
        await using var host = await StartAsync(
            "{\"answer\":42}", configureServices: static services => services.AddSingleton<IStructuredResponseValidator>(new ThrowingValidator()));

        using var response = await PostBufferedAsync(host);

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);

        var run = await SingleRunAsync(host);

        run.Status.ShouldBe(RunStatus.Failed);
        run.Error!.Class.ShouldBe(RunErrorClass.StructuredResponseInvalid);
    }

    [Fact]
    public async Task Streaming_branch_still_closes_the_run_as_failed_after_the_content_already_streamed()
    {
        await using var host = await StartAsync("not valid json");

        // No Idempotency-Key header: this hits the streaming (SSE) branch.
        using var response = await host.Client.PostAsJsonAsync(
            Run, new AgentRunRequest { Message = "hello" }, TestContext.Current.CancellationToken);

        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        // The (invalid) content still reached the client - it cannot be un-sent.
        body.ShouldContain("not valid json", Case.Sensitive);
        body.ShouldContain($"\"type\":\"{TraconErrorTypes.StructuredResponseInvalid}\"", Case.Sensitive);

        var run = await SingleRunAsync(host);

        run.Status.ShouldBe(RunStatus.Failed);
        run.Error!.Class.ShouldBe(RunErrorClass.StructuredResponseInvalid);
        (await EventTypesAsync(host, run.Id)).ShouldContain("StructuredResponseRejected");
    }

    [Fact]
    public async Task The_raw_response_text_never_reaches_the_run_error_message_or_the_rejection_events_own_fields()
    {
        const string SecretLookingText = "internal-only-token-should-not-leak";

        await using var host = await StartAsync(SecretLookingText);

        using var response = await PostBufferedAsync(host);

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);

        var run = await SingleRunAsync(host);

        run.Error!.Message.ShouldNotContain(SecretLookingText, Case.Insensitive);

        var eventsBody = await EventTypesAsync(host, run.Id);

        // 🚨 The WHOLE stream is not redacted: RunStarted legitimately carries
        // the raw user prompt (the eval-promotion source). Only the
        // StructuredResponseRejected event's OWN line must exclude the raw
        // response - same boundary ContentGuardEndpointTests measures for
        // ContentBlocked/ContentMasked.
        var rejectedLines = eventsBody
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(static line => line.Contains("StructuredResponseRejected", StringComparison.Ordinal))
            .ToList();

        rejectedLines.ShouldNotBeEmpty();

        foreach (var line in rejectedLines)
        {
            line.ShouldNotContain(SecretLookingText, Case.Insensitive);
        }
    }

    [Fact]
    public async Task A_validator_that_throws_a_cancellation_nobody_requested_fails_the_run()
    {
        await using var host = await StartAsync(
            "{\"answer\":42}", configureServices: static services => services.AddSingleton<IStructuredResponseValidator>(new SelfCancelingValidator()));

        using var response = await PostBufferedAsync(host);

        // 🚨 changed this. The validator throws an
        // OperationCanceledException while NOTHING was cancelled - the same
        // shape HttpClient produces on its own request timeout. It used to be
        // taken at face value: the run closed as Canceled, the endpoint's
        // cancellation handler wrote nothing, and the caller got ASP.NET
        // Core's default 200 with an empty body - a failure that looked like a
        // success. The status now comes from the run's own token, not from the
        // exception type, so this is a failure and says so.
        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);

        var run = await SingleRunAsync(host);

        run.Status.ShouldBe(RunStatus.Failed);

        // Since the class fix a cancellation nobody requested is a
        // validator FAILURE like any other, so it takes the same fail-closed
        // branch as A_throwing_consumer_validator_rejects_fail_closed: the
        // response is rejected. Before, the exception slipped past the
        // validator's catch and failed the run with an unclassified error.
        run.Error!.Class.ShouldBe(RunErrorClass.StructuredResponseInvalid);
    }

    [Fact]
    public async Task A_sink_that_cannot_observe_the_rejection_event_still_fails_the_run()
    {
        // Observability must not block the reject decision (the rule,
        // applied to this seam): an IRunEventSink that throws must still let
        // the run close as Failed with the event written to the store.
        await using var host = await StartAsync(
            "not valid json", configureServices: static services => services.AddSingleton<IRunEventSink>(new ThrowingRunEventSink()));

        using var response = await PostBufferedAsync(host);

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);

        var run = await SingleRunAsync(host);

        run.Status.ShouldBe(RunStatus.Failed);
        run.Error!.Class.ShouldBe(RunErrorClass.StructuredResponseInvalid);
        (await EventTypesAsync(host, run.Id)).ShouldContain("StructuredResponseRejected");
    }

    /// <summary>
    /// A response that stops at a tool approval carries no assistant text yet.
    /// The validator must not read it as an empty structured answer and fail the run
    /// before it can wait for the approval.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_response_that_stops_at_an_approval_waits_for_it_instead_of_failing_validation(bool streaming)
    {
        await using var host = await TraconTestHost.StartAsync(
            static builder => builder
                .AddTool(
                    (Func<string, string>)(orderId => $"{{\"canceled\":\"{orderId}\"}}"),
                    name: "cancel_order",
                    description: "Cancels an order.",
                    configure: static options => options.RequiresApproval = true)
                .AddModelProvider(new FakeModelProvider("structured")
                    .CallsTool("cancel_order", new { orderId = "7" })
                    .EchoesLastToolResult())
                .AddAgent(JsonSchemaAgent() with { ToolNames = ["cancel_order"] }),
            configureServices: static services => services.Configure<TraconStructuredResponseOptions>(static options => options.Enabled = true));

        using var request = new HttpRequestMessage(HttpMethod.Post, Run)
        {
            Content = JsonContent.Create(new AgentRunRequest { Message = "cancel order 7", SessionId = "structured-session" }),
        };

        if (!streaming)
        {
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        }

        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        var run = await SingleRunAsync(host);

        run.Status.ShouldBe(RunStatus.AwaitingApproval, run.Error?.Message);
        (await EventTypesAsync(host, run.Id)).ShouldNotContain("StructuredResponseRejected");
    }

    /// <summary>
    /// The same class as the approval: a response that stops at a
    /// client-side tool call waits for the caller's tool result and has no text yet.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_response_that_stops_at_a_client_tool_call_is_returned_instead_of_failing_validation(bool streaming)
    {
        await using var host = await TraconTestHost.StartAsync(
            static builder => builder
                .AddClientTool(
                    "read_page_title",
                    "Reads the current browser page title.",
                    System.Text.Json.JsonDocument.Parse("{\"type\":\"object\",\"properties\":{}}").RootElement)
                .AddModelProvider(new FakeModelProvider("structured")
                    .CallsTool("read_page_title")
                    .EchoesLastToolResult())
                .AddAgent(JsonSchemaAgent() with { ToolNames = ["read_page_title"] }),
            configureServices: static services => services.Configure<TraconStructuredResponseOptions>(static options => options.Enabled = true));

        using var request = new HttpRequestMessage(HttpMethod.Post, Run)
        {
            Content = JsonContent.Create(new AgentRunRequest { Message = "what is the page title?", SessionId = "client-tool-session" }),
        };

        if (!streaming)
        {
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        }

        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        var run = await SingleRunAsync(host);

        run.Status.ShouldNotBe(RunStatus.Failed, run.Error?.Message);
        (await EventTypesAsync(host, run.Id)).ShouldNotContain("StructuredResponseRejected");
    }

    /// <summary>
    /// <c>RunAsync&lt;T&gt;</c> puts the schema of <c>T</c> into the run's options and the model answers to that schema. The validator was handed
    /// the definition's schema instead, so one that checks conformance refused a correct answer.
    /// </summary>
    [Fact]
    public async Task The_validator_gets_the_schema_the_run_asked_for_and_not_the_definitions()
    {
        var validator = new RecordingValidator();
        await using var host = await StartAsync(
            "{\"first\":\"a\"}", configureServices: services => services.AddSingleton<IStructuredResponseValidator>(validator));
        var agent = (await host.Services.GetRequiredService<IAgentCatalog>()
            .ResolveAsync("structured-agent", cancellationToken: TestContext.Current.CancellationToken)).ShouldNotBeNull();

        await agent.RunAsync<Dictionary<string, string>>("answer", cancellationToken: TestContext.Current.CancellationToken);
        await agent.RunAsync("answer", cancellationToken: TestContext.Current.CancellationToken);

        validator.Seen.Count.ShouldBe(2);
        validator.Seen[0].Kind.ShouldBe(AgentResponseFormatKind.JsonSchema);
        string.Equals(validator.Seen[0].SchemaName, "answer", StringComparison.Ordinal).ShouldBeFalse();
        validator.Seen[0].Schema.ShouldNotBeNull().GetRawText().ShouldContain("additionalProperties");
        validator.Seen[1].SchemaName.ShouldBe("answer", "a run with no format of its own is judged by the definition's");
    }

    [Fact]
    public async Task A_run_that_asks_for_text_is_not_judged_as_the_definitions_json()
    {
        await using var host = await StartAsync("plain words");
        var agent = (await host.Services.GetRequiredService<IAgentCatalog>()
            .ResolveAsync("structured-agent", cancellationToken: TestContext.Current.CancellationToken)).ShouldNotBeNull();

        var response = await agent.RunAsync(
            "answer",
            options: new TraconRunOptions { ResponseFormat = Microsoft.Extensions.AI.ChatResponseFormat.Text },
            cancellationToken: TestContext.Current.CancellationToken);

        response.Text.ShouldBe("plain words");
    }

    private sealed class RecordingValidator : IStructuredResponseValidator
    {
        public List<StructuredResponseValidationContext> Seen { get; } = [];

        public ValueTask<StructuredResponseValidationResult> ValidateAsync(
            StructuredResponseValidationContext context, CancellationToken cancellationToken = default)
        {
            Seen.Add(context);

            return new(StructuredResponseValidationResult.Valid);
        }
    }

    private static Task<TraconTestHost> StartAsync(
        string modelResponse, bool enabled = true, Action<IServiceCollection>? configureServices = null)
        => TraconTestHost.StartAsync(
            builder => builder
                .AddModelProvider(new FakeModelProvider("structured").RespondsWith(modelResponse, modelResponse))
                .AddAgent(JsonSchemaAgent()),
            configureServices: services =>
            {
                services.Configure<TraconStructuredResponseOptions>(options => options.Enabled = enabled);
                configureServices?.Invoke(services);
            });

    private static AgentDefinition JsonSchemaAgent() => new()
    {
        Name = "structured-agent",
        DisplayName = "Structured Agent",
        Description = "An agent asking for a JSON Schema response, used by structured response tests.",
        Instructions = "Reply briefly.",
        Model = new ModelBinding
        {
            Provider = "structured",
            Model = "structured-1",
            ResponseFormat = new AgentResponseFormat
            {
                Kind = AgentResponseFormatKind.JsonSchema,
                Schema = System.Text.Json.JsonDocument.Parse("{\"type\":\"object\"}").RootElement,
                SchemaName = "answer",
            },
        },
        Origin = AgentDefinitionOrigin.Code,
    };

    private static async Task<RunRecord> SingleRunAsync(TraconTestHost host)
    {
        var runs = await host.Client.GetFromJsonAsync<List<RunRecord>>(
            new Uri("/tracon/api/runs", UriKind.Relative), TestContext.Current.CancellationToken);

        return runs.ShouldHaveSingleItem();
    }

    private static async Task<string> EventTypesAsync(TraconTestHost host, Guid runId)
        => await host.Client.GetStringAsync(
            new Uri($"/tracon/api/runs/{runId}/events", UriKind.Relative), TestContext.Current.CancellationToken);

    /// <summary>
    /// Enters the non-streaming branch. A request carrying the
    /// <c>Idempotency-Key</c> header runs with a single JSON response instead
    /// of SSE.
    /// </summary>
    private static async Task<HttpResponseMessage> PostBufferedAsync(TraconTestHost host)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Run)
        {
            Content = JsonContent.Create(new AgentRunRequest { Message = "hello" }),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));

        return await host.Client.SendAsync(request, TestContext.Current.CancellationToken).ConfigureAwait(false);
    }

    private sealed class ThrowingValidator : IStructuredResponseValidator
    {
        public ValueTask<StructuredResponseValidationResult> ValidateAsync(
            StructuredResponseValidationContext context, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("the consumer's own validator is broken");
    }

    private sealed class SelfCancelingValidator : IStructuredResponseValidator
    {
        public ValueTask<StructuredResponseValidationResult> ValidateAsync(
            StructuredResponseValidationContext context, CancellationToken cancellationToken = default)
            => throw new OperationCanceledException("simulated: the run was canceled while validation was in flight");
    }

    /// <summary>A sink whose writes always throw - proves a broken observability target never blocks the reject decision.</summary>
    private sealed class ThrowingRunEventSink : IRunEventSink
    {
        public ValueTask OnEventAsync(RunEvent runEvent, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("sink unavailable");
    }
}
