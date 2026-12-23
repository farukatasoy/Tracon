using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Agents.AI;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// Files the Anthropic and Google client libraries leave out of a request, and files a tool returned that a library would
/// write as base64 text, read from the body each provider is really sent.
/// </summary>
public sealed class ProviderAttachmentTests
{
    private const string Chat = """{"id":"c","object":"chat.completion","created":1,"model":"m","choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}]}""";
    private const string ChatCall = """{"id":"c","object":"chat.completion","created":1,"model":"m","choices":[{"index":0,"message":{"role":"assistant","content":null,"tool_calls":[{"id":"call-1","type":"function","function":{"name":"record","arguments":"{}"}}]},"finish_reason":"tool_calls"}]}""";
    private const string Responses = """{"id":"r","object":"response","created_at":1,"status":"completed","model":"m","output":[{"type":"message","id":"i","status":"completed","role":"assistant","content":[{"type":"output_text","text":"ok","annotations":[]}]}]}""";
    private const string ResponsesCall = """{"id":"r","object":"response","created_at":1,"status":"completed","model":"m","output":[{"type":"function_call","id":"fc","status":"completed","call_id":"call-1","name":"record","arguments":"{}"}]}""";
    private const string Anthropic = """{"id":"msg","type":"message","role":"assistant","model":"m","content":[{"type":"text","text":"ok"}],"stop_reason":"end_turn","stop_sequence":null,"usage":{"input_tokens":1,"output_tokens":1}}""";
    private const string AnthropicCall = """{"id":"msg","type":"message","role":"assistant","model":"m","content":[{"type":"tool_use","id":"call-1","name":"record","input":{}}],"stop_reason":"tool_use","stop_sequence":null,"usage":{"input_tokens":1,"output_tokens":1}}""";
    private const string Google = """{"candidates":[{"content":{"role":"model","parts":[{"text":"ok"}]},"finishReason":"STOP"}]}""";
    private const string GoogleCall = """{"candidates":[{"content":{"role":"model","parts":[{"functionCall":{"name":"record","args":{}}}]},"finishReason":"STOP"}]}""";

    /// <summary>ASCII whose base64 has neither <c>+</c> nor <c>/</c>, so no JSON writer escapes it.</summary>
    private const string Marker = "TRACONMARKER";

    private static readonly string Base64Marker = Convert.ToBase64String(Encoding.ASCII.GetBytes(Marker));

    private static readonly Uri RunUri = new("/tracon/api/agents/reader/run", UriKind.Relative);

    [Theory]
    [InlineData(AnthropicProviderNames.Anthropic, "data", "audio/ogg")]
    [InlineData(AnthropicProviderNames.Anthropic, "data", "audio/wav")]
    [InlineData(AnthropicProviderNames.Anthropic, "data", "video/mp4")]
    [InlineData(AnthropicProviderNames.Anthropic, "data", "application/json")]
    [InlineData(AnthropicProviderNames.Anthropic, "uri", "text/html")]
    [InlineData(AnthropicProviderNames.Anthropic, "uri", "audio/wav")]
    [InlineData(GoogleProviderNames.Google, "hosted", "application/pdf")]
    public async Task A_file_the_library_leaves_out_is_refused_before_anything_is_sent(string providerName, string kind, string mediaType)
    {
        await using var server = await ScriptedAnswerServer.StartAsync(static context => AnswerAsync(context, calls: false));
        await using var host = await StartAsync(server.BaseAddress, providerName);
        using var client = host.Services.GetServices<IModelProvider>()
            .Single(candidate => string.Equals(candidate.Name, providerName, StringComparison.Ordinal))
            .CreateChatClient(new ModelBinding { Provider = providerName, Model = "m" });
        AIContent file = kind switch
        {
            "data" => new DataContent(Encoding.ASCII.GetBytes(Marker), mediaType),
            "uri" => new UriContent(new Uri("https://files.example/a"), mediaType),
            _ => new HostedFileContent("file-1") { MediaType = mediaType },
        };
        var message = new ChatMessage(ChatRole.User, [new TextContent("Read it."), file]);

        var refusal = await Should.ThrowAsync<TraconAttachmentUnsupportedException>(
            async () => await client.GetResponseAsync([message], cancellationToken: TestContext.Current.CancellationToken));
        refusal.ProviderName.ShouldBe(providerName);
        refusal.MediaType.ShouldBe(mediaType);
        await Should.ThrowAsync<TraconAttachmentUnsupportedException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([message], cancellationToken: TestContext.Current.CancellationToken))
            {
                // The refusal comes before the first update.
            }
        });
        server.Bodies.ShouldBeEmpty();

        // The same file in an earlier turn is a note.
        message.AdditionalProperties = [];
        await client.GetResponseAsync(
            [message.WithAgentRequestMessageSource(AgentRequestMessageSourceType.ChatHistory), new ChatMessage(ChatRole.User, "And now?")],
            cancellationToken: TestContext.Current.CancellationToken);

        server.Bodies.ShouldHaveSingleItem().ToJsonString().ShouldContain($"of type {mediaType} is not included: this model cannot read it.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_anthropic_run_with_audio_fails_with_its_own_error_and_the_next_turn_goes_on(bool withFallback)
    {
        await using var server = await ScriptedAnswerServer.StartAsync(static context => AnswerAsync(context, calls: false));
        await using var host = await StartAsync(
            server.BaseAddress,
            AnthropicProviderNames.Anthropic,
            fallbacks: withFallback ? [new ModelFallback { Provider = "echo", Model = "echo-1" }] : []);
        using var content = new MultipartFormDataContent { { new ByteArrayContent([.. "OggS"u8, .. Encoding.ASCII.GetBytes(Marker)]), "file", "voice.ogg" } };
        using var uploaded = await host.Client.PostAsync(new Uri("/tracon/api/attachments", UriKind.Relative), content);
        var attachment = (await TraconTestHost.ReadJsonAsync(uploaded)).GetProperty("id").GetGuid();

        using var run = await RunAsync(host, new AgentRunRequest { Message = "Transcribe it.", SessionId = "voice", AttachmentIds = [attachment] });
        var body = await run.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        server.Bodies.ShouldBeEmpty();
        run.StatusCode.ShouldBe(withFallback ? HttpStatusCode.OK : HttpStatusCode.UnprocessableEntity, body);

        if (!withFallback)
        {
            body.ShouldContain("attachment_unsupported");
        }

        using var next = await RunAsync(host, new AgentRunRequest { Message = "Thanks.", SessionId = "voice" });

        next.StatusCode.ShouldBe(HttpStatusCode.OK, await next.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var sent = server.Bodies.ShouldHaveSingleItem().ToJsonString();
        sent.ShouldNotContain(Base64Marker);
        sent.Contains("of type audio/ogg is not included", StringComparison.Ordinal).ShouldBe(withFallback, sent);
    }

    [Theory]
    [InlineData(OpenAIProviderNames.ChatCompletions, "audio/ogg", false)]
    [InlineData(OpenAIProviderNames.ChatCompletions, "audio/ogg", true)]
    [InlineData(OpenAIProviderNames.ChatCompletions, "image/png", false)]
    [InlineData(OpenAIProviderNames.ChatCompletions, "application/pdf", true)]
    [InlineData(AzureOpenAIProviderNames.AzureOpenAI, "audio/ogg", false)]
    [InlineData(AnthropicProviderNames.Anthropic, "audio/ogg", false)]
    [InlineData(AnthropicProviderNames.Anthropic, "audio/ogg", true)]
    [InlineData(GoogleProviderNames.Google, "audio/ogg", false)]
    [InlineData(GoogleProviderNames.Google, "audio/ogg", true)]
    public async Task A_file_a_tool_returned_that_would_go_as_base64_text_is_a_note(string providerName, string mediaType, bool list)
    {
        var sent = await SentAfterTheToolAsync(providerName, mediaType, list);

        sent.ShouldNotContain(Base64Marker);
        sent.ShouldContain($"of type {mediaType} (12 bytes)");
        sent.ShouldContain("did not see the file");
        sent.Contains("Here is the clip.", StringComparison.Ordinal).ShouldBe(list, "the text beside the file still reaches the model");
    }

    [Theory]
    [InlineData(OpenAIProviderNames.Responses, "audio/ogg", false)]
    [InlineData(OpenAIProviderNames.Responses, "application/pdf", true)]
    [InlineData(AnthropicProviderNames.Anthropic, "image/png", false)]
    [InlineData(AnthropicProviderNames.Anthropic, "application/pdf", true)]
    [InlineData(GoogleProviderNames.Google, "image/png", false)]
    public async Task A_file_a_tool_returned_that_goes_as_a_file_stays_one(string providerName, string mediaType, bool list)
    {
        var sent = await SentAfterTheToolAsync(providerName, mediaType, list);

        sent.ShouldContain(Base64Marker);
        sent.ShouldNotContain("did not see the file");
    }

    [Theory]
    [InlineData(OpenAIProviderNames.ChatCompletions, "audio/ogg", false)]
    [InlineData(OpenAIProviderNames.ChatCompletions, "audio/ogg", true)]
    [InlineData(OpenAIProviderNames.Responses, "audio/ogg", false)]
    [InlineData(OpenAIProviderNames.Responses, "audio/ogg", true)]
    [InlineData(AnthropicProviderNames.Anthropic, "image/png", false)]
    [InlineData(AnthropicProviderNames.Anthropic, "image/png", true)]
    [InlineData(GoogleProviderNames.Google, "image/png", true)]
    public async Task A_stored_tool_result_does_not_come_back_as_base64_text(string providerName, string mediaType, bool list)
    {
        using var database = new TempSqliteDatabase("tool-file-history");
        await using var server = await ScriptedAnswerServer.StartAsync(static context => AnswerAsync(context, calls: true));
        await using var host = await StartAsync(server.BaseAddress, providerName, ToolReturning(mediaType, list), builder => builder.UseSqlite(database.ConnectionString));

        foreach (var message in new[] { "Record it.", "What did you record?" })
        {
            using var run = await RunAsync(host, new AgentRunRequest { Message = message, SessionId = "clip" });
            run.StatusCode.ShouldBe(HttpStatusCode.OK, await run.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        server.Bodies.Count.ShouldBe(3);
        var later = server.Bodies.Last().ToJsonString();
        later.ShouldContain("What did you record?");
        later.ShouldNotContain(Base64Marker, Case.Sensitive);
        later.ShouldContain($"of type {mediaType} (12 bytes)");
    }

    private static async Task<string> SentAfterTheToolAsync(string providerName, string mediaType, bool list)
    {
        await using var server = await ScriptedAnswerServer.StartAsync(static context => AnswerAsync(context, calls: true));
        await using var host = await StartAsync(server.BaseAddress, providerName, ToolReturning(mediaType, list));

        using var run = await RunAsync(host, new AgentRunRequest { Message = "Record it." });
        run.StatusCode.ShouldBe(HttpStatusCode.OK, await run.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        server.Bodies.Count.ShouldBe(2);

        return server.Bodies.Last().ToJsonString();
    }

    private static Action<ITraconBuilder> ToolReturning(string mediaType, bool list)
    {
        DataContent Clip() => new(Encoding.ASCII.GetBytes(Marker), mediaType) { Name = "clip.bin" };

        return builder =>
        {
            if (list)
            {
                builder.AddTool(
                    (Func<IReadOnlyList<AIContent>>)(() => [new TextContent("Here is the clip."), Clip()]),
                    name: "record",
                    description: "Records a clip.");
            }
            else
            {
                builder.AddTool((Func<AIContent>)Clip, name: "record", description: "Records a clip.");
            }
        };
    }

    /// <summary>Answers in the protocol of the path; the first request gets a tool call when the test asks for one.</summary>
    private static async Task AnswerAsync(HttpContext context, bool calls)
    {
        var path = context.Request.Path.Value!;

        // A request that already holds the tool's result gets the final answer.
        context.Request.Body.Position = 0;
        using var reader = new StreamReader(context.Request.Body, leaveOpen: true);
        var sent = await reader.ReadToEndAsync(context.RequestAborted);
        var answered = !calls
            || sent.Contains("tool_call_id", StringComparison.Ordinal)
            || sent.Contains("function_call_output", StringComparison.Ordinal)
            || sent.Contains("tool_result", StringComparison.Ordinal)
            || sent.Contains("functionResponse", StringComparison.Ordinal);

        await context.Response.WriteAsync(
            path switch
            {
                _ when path.EndsWith("/responses", StringComparison.Ordinal) => answered ? Responses : ResponsesCall,
                _ when path.EndsWith("/messages", StringComparison.Ordinal) => answered ? Anthropic : AnthropicCall,
                _ when path.Contains(":generateContent", StringComparison.Ordinal) => answered ? Google : GoogleCall,
                _ => answered ? Chat : ChatCall,
            },
            context.RequestAborted);
    }

    private static Task<TraconTestHost> StartAsync(
        Uri endpoint,
        string providerName,
        Action<ITraconBuilder>? configure = null,
        Action<ITraconBuilder>? configureStore = null,
        params ModelFallback[] fallbacks)
        => TraconTestHost.StartAsync(builder =>
        {
            var root = new Uri(endpoint, "/");
            builder
                .UseOpenAI("test-key", options =>
                {
                    options.Endpoint = endpoint;
                    options.EnableResponsesSurface = true;
                    options.MaxRetries = 0;
                })
                .UseAzureOpenAI(endpoint, "test-key")
                .UseAnthropic("test-key", options =>
                {
                    options.Endpoint = root;
                    options.MaxRetries = 0;
                })
                .UseGoogle("test-key", options => options.Endpoint = root)
                .AddAgent(new AgentDefinition
                {
                    Name = "reader",
                    Instructions = "Answer.",
                    Model = new ModelBinding { Provider = providerName, Model = "m", Fallbacks = [.. fallbacks] },
                    ToolNames = configure is null ? [] : ["record"],
                    Origin = AgentDefinitionOrigin.Code,
                });
            configure?.Invoke(builder);
            configureStore?.Invoke(builder);
        });

    private static async Task<HttpResponseMessage> RunAsync(TraconTestHost host, AgentRunRequest run)
    {
        // An idempotency key makes the run a buffered one.
        using var request = new HttpRequestMessage(HttpMethod.Post, RunUri) { Content = JsonContent.Create(run) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));

        return await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
    }
}
