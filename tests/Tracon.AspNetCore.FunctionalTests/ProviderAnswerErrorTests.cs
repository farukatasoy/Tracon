using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
// Tracon.Testing's fake, not the one of the infrastructure folder.
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A provider that answers <c>200</c> and then says, inside the answer, that it failed, or stops before it says the answer
/// is complete: the call failed.
/// </summary>
/// <remarks>
/// <para>
/// A server reports a failure that way once its status line is sent. The OpenAI client library skips the error event of a
/// Chat Completions stream and ends the stream, so the run read <c>Completed</c> with a partial answer, no fallback model
/// was tried and no <c>run.failed</c> webhook went out. The shape was first seen on a local server whose model wrote a malformed
/// tool call.
/// </para>
/// <para>
/// The real client reads a real socket through a real host, so what the library does with the event is part of the test.
/// </para>
/// </remarks>
public sealed class ProviderAnswerErrorTests
{
    private const string Partial = """{"id":"c1","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"index":0,"delta":{"role":"assistant","content":"partial"},"finish_reason":null}]}""";
    private const string Finished = """{"id":"c1","object":"chat.completion.chunk","created":1,"model":"m","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""";
    private const string ServerError = """{"error":{"message":"Inference failed: simulated","type":"server_error"}}""";

    private static readonly Uri RunUri = new("/tracon/api/agents/answer-agent/run", UriKind.Relative);

    [Fact]
    public async Task An_error_event_after_a_partial_answer_fails_the_run()
    {
        await using var server = await StartServerAsync(Partial, ServerError);
        await using var host = await StartHostAsync(server);

        var body = await RunAsync(host, streamed: true);

        body.ShouldContain("partial", Case.Sensitive, "what the model wrote before it failed still reached the caller");
        body.ShouldContain("event: error");
        body.ShouldNotContain("simulated", Case.Sensitive, "the provider's words are not the caller's");

        var run = await SingleRunAsync(host);
        run.Status.ShouldBe(RunStatus.Failed);
        run.Error.ShouldNotBeNull().Type.ShouldBe("upstream_error");
        server.ChatCompletionCallCount.ShouldBe(1, "a call that failed inside its answer is not sent again by the client");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_error_before_any_content_moves_the_call_to_the_fallback_model(bool streamed)
    {
        await using var server = await StartServerAsync(ServerError);
        await using var host = await StartHostAsync(server, withFallback: true);

        (await RunAsync(host, streamed)).ShouldContain("from the fallback");

        (await SingleRunAsync(host)).Status.ShouldBe(RunStatus.Completed);
    }

    /// <summary>A bad request is the caller's on every provider: the chain does not hide it behind another model.</summary>
    [Fact]
    public async Task An_error_event_that_names_a_bad_request_does_not_move_to_the_fallback_model()
    {
        await using var server = await StartServerAsync("""{"error":{"message":"Too long.","type":"invalid_request_error","code":"context_length_exceeded"}}""");
        await using var host = await StartHostAsync(server, withFallback: true);

        (await RunAsync(host, streamed: true)).ShouldNotContain("from the fallback");

        var run = await SingleRunAsync(host);
        run.Status.ShouldBe(RunStatus.Failed);
        run.Error.ShouldNotBeNull().Message.ShouldContain("HTTP 400");
    }

    [Theory]
    [InlineData("a chunk and no end")]
    [InlineData("an empty body")]
    public async Task A_stream_that_ends_before_the_answer_is_complete_fails_the_run(string shape)
    {
        await using var server = await StartServerAsync(shape.StartsWith("a chunk", StringComparison.Ordinal) ? [Partial] : []);
        await using var host = await StartHostAsync(server);

        await RunAsync(host, streamed: true);

        (await SingleRunAsync(host)).Status.ShouldBe(RunStatus.Failed);
    }

    /// <summary>A compatible server may leave out either sign of the end. One of them is enough.</summary>
    [Theory]
    [InlineData(Partial, Finished)]
    [InlineData(Partial, "[DONE]")]
    public async Task A_stream_that_shows_one_sign_of_its_end_is_complete(string first, string last)
    {
        await using var server = await StartServerAsync(first, last);
        await using var host = await StartHostAsync(server);

        (await RunAsync(host, streamed: true)).ShouldContain("partial");

        (await SingleRunAsync(host)).Status.ShouldBe(RunStatus.Completed);
    }

    [Theory]
    [InlineData("""{"type":"error","code":"server_error","message":"Simulated.","param":null,"sequence_number":1}""")]
    [InlineData("""{"type":"response.failed","sequence_number":1,"response":{"id":"r1","object":"response","created_at":1,"status":"failed","model":"m","output":[],"error":{"code":"server_error","message":"Simulated."}}}""")]
    [InlineData(null)]
    public async Task A_failed_stream_of_the_Responses_API_fails_the_call(string? failure)
    {
        await using var server = await ScriptedAnswerServer.StartAsync(async context =>
        {
            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync(
                "data: {\"type\":\"response.output_text.delta\",\"sequence_number\":0,\"item_id\":\"i\",\"output_index\":0,\"content_index\":0,\"delta\":\"partial\",\"logprobs\":[]}\n\n",
                context.RequestAborted);

            if (failure is not null)
            {
                await context.Response.WriteAsync($"data: {failure}\n\n", context.RequestAborted);
            }
        });
        await using var services = Services(server.BaseAddress);
        using var client = Client(services, OpenAIProviderNames.Responses);

        var failed = await Should.ThrowAsync<BrokenProviderAnswerException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync("hello", cancellationToken: TestContext.Current.CancellationToken))
            {
                _ = update;
            }
        });

        failed.StatusCode.ShouldBeNull();
    }

    [Fact]
    public async Task A_buffered_Responses_answer_whose_generation_failed_fails_the_call()
    {
        await using var server = await ScriptedAnswerServer.StartAsync(static context => context.Response.WriteAsync(
            """{"id":"r1","object":"response","created_at":1,"status":"failed","model":"m","output":[],"error":{"code":"rate_limit_exceeded","message":"Slow down."}}""",
            context.RequestAborted));
        await using var services = Services(server.BaseAddress);
        using var client = Client(services, OpenAIProviderNames.Responses);

        var failed = await Should.ThrowAsync<BrokenProviderAnswerException>(
            () => client.GetResponseAsync("hello", cancellationToken: TestContext.Current.CancellationToken));

        failed.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
    }

    private static Task<FakeOpenAiCompatibleServer> StartServerAsync(params string[] events)
        => StartServerCoreAsync(events);

    // A buffered request gets the first event as its whole body.
    private static async Task<FakeOpenAiCompatibleServer> StartServerCoreAsync(string[] events)
    {
        var server = await FakeOpenAiCompatibleServer.StartAsync();

        server.ChatCompletionOverride = async (context, _) =>
        {
            context.Response.StatusCode = 200;

            if (server.ChatCompletionBodies[^1]["stream"]?.GetValue<bool>() is not true)
            {
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(events[0], Encoding.UTF8, context.RequestAborted);

                return;
            }

            context.Response.ContentType = "text/event-stream";

            foreach (var data in events)
            {
                await context.Response.WriteAsync($"data: {data}\n\n", Encoding.UTF8, context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
            }
        };

        return server;
    }

    private static Task<TraconTestHost> StartHostAsync(FakeOpenAiCompatibleServer server, bool withFallback = false)
        => TraconTestHost.StartAsync(builder => builder
            .UseOpenAICompatible("answer-primary", options => options.Endpoint = server.BaseAddress)
            .AddModelProvider(new FakeModelProvider("answer-fallback").ForModel("fallback-1", static model => model.RespondsWith("from the fallback")))
            .AddAgent(new AgentDefinition
            {
                Name = "answer-agent",
                Instructions = "Answer.",
                Model = new ModelBinding
                {
                    Provider = "answer-primary",
                    Model = "m",
                    Fallbacks = withFallback ? [new ModelFallback { Provider = "answer-fallback", Model = "fallback-1" }] : [],
                },
                Origin = AgentDefinitionOrigin.Code,
            }));

    private static async Task<string> RunAsync(TraconTestHost host, bool streamed)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, RunUri)
        {
            Content = JsonContent.Create(new AgentRunRequest { Message = "hello" }),
        };

        if (!streamed)
        {
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        }

        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        return await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    }

    private static async Task<RunRecord> SingleRunAsync(TraconTestHost host)
        => (await host.Services.GetRequiredService<IRunStore>().QueryRunsAsync(new RunQuery(), TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem();

    private static ServiceProvider Services(Uri endpoint)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTracon().UseOpenAI("test-key", options =>
        {
            options.Endpoint = endpoint;
            options.EnableResponsesSurface = true;
        });

        return services.BuildServiceProvider();
    }

    private static IChatClient Client(ServiceProvider services, string providerName)
        => services.GetServices<IModelProvider>()
            .Single(candidate => string.Equals(candidate.Name, providerName, StringComparison.Ordinal))
            .CreateChatClient(new ModelBinding { Provider = providerName, Model = "m" });
}
