using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Agents.AI;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A file the OpenAI client library would leave out of a request: a turn that holds one is refused before anything is
/// sent, a fallback link that can read it is tried, and a later turn sends a note in its place.
/// </summary>
/// <remarks>What the model is sent is read from the socket: the options object would not show that a part was dropped.</remarks>
public sealed class OpenAIUnsupportedAttachmentTests
{
    private const string Chat = """{"id":"c","object":"chat.completion","created":1,"model":"m","choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}]}""";
    private const string Responses = """{"id":"r","object":"response","created_at":1,"status":"completed","model":"m","output":[{"type":"message","id":"i","status":"completed","role":"assistant","content":[{"type":"output_text","text":"ok","annotations":[]}]}]}""";

    /// <summary>ASCII whose base64 has neither <c>+</c> nor <c>/</c>, so no JSON writer escapes it.</summary>
    private const string Marker = "TRACONMARKER";

    private static readonly string Base64Marker = Convert.ToBase64String(Encoding.ASCII.GetBytes(Marker));

    private static readonly Uri RunUri = new("/tracon/api/agents/reader/run", UriKind.Relative);

    [Theory]
    [InlineData(OpenAIProviderNames.ChatCompletions, "data", "audio/ogg")]
    [InlineData(OpenAIProviderNames.ChatCompletions, "data", "video/mp4")]
    [InlineData(OpenAIProviderNames.ChatCompletions, "data", "application/json")]
    [InlineData(OpenAIProviderNames.ChatCompletions, "uri", "application/pdf")]
    [InlineData(OpenAIProviderNames.ChatCompletions, "uri", "text/html")]
    [InlineData(OpenAIProviderNames.ChatCompletions, "uri", "audio/wav")]
    [InlineData(OpenAIProviderNames.Responses, "data", "audio/mpeg")]
    [InlineData(OpenAIProviderNames.Responses, "data", "audio/wav")]
    [InlineData(OpenAIProviderNames.Responses, "data", "audio/ogg")]
    [InlineData(OpenAIProviderNames.Responses, "data", "video/mp4")]
    [InlineData(OpenAIProviderNames.Responses, "data", "application/json")]
    [InlineData(OpenAIProviderNames.Responses, "uri", "text/html")]
    [InlineData(OpenAIProviderNames.Responses, "uri", "audio/wav")]
    [InlineData(AzureOpenAIProviderNames.AzureOpenAI, "data", "audio/ogg")]
    [InlineData(AzureOpenAIProviderNames.AzureOpenAI, "uri", "application/pdf")]
    public async Task A_file_the_api_cannot_carry_is_refused_before_anything_is_sent(string providerName, string kind, string mediaType)
    {
        await using var server = await ScriptedAnswerServer.StartAsync(Answer);
        await using var services = Services(server.BaseAddress);
        using var client = Client(services, providerName);
        var message = new ChatMessage(ChatRole.User, [new TextContent("Read it."), File(kind, mediaType)]);

        var refusal = await Should.ThrowAsync<TraconAttachmentUnsupportedException>(
            async () => await client.GetResponseAsync([message], cancellationToken: TestContext.Current.CancellationToken));
        refusal.ProviderName.ShouldBe(providerName);
        refusal.MediaType.ShouldBe(mediaType);
        refusal.ErrorType.ShouldBe("attachment_unsupported");

        await Should.ThrowAsync<TraconAttachmentUnsupportedException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([message], cancellationToken: TestContext.Current.CancellationToken))
            {
                // The refusal comes before the first update.
            }
        });

        server.Bodies.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(OpenAIProviderNames.ChatCompletions, "data", "image/png")]
    [InlineData(OpenAIProviderNames.ChatCompletions, "data", "application/pdf")]
    [InlineData(OpenAIProviderNames.ChatCompletions, "data", "audio/mpeg")]
    [InlineData(OpenAIProviderNames.ChatCompletions, "data", "audio/wav")]
    [InlineData(OpenAIProviderNames.ChatCompletions, "uri", "image/png")]
    [InlineData(OpenAIProviderNames.ChatCompletions, "hosted", "application/pdf")]
    [InlineData(OpenAIProviderNames.Responses, "data", "image/png")]
    [InlineData(OpenAIProviderNames.Responses, "data", "application/pdf")]
    [InlineData(OpenAIProviderNames.Responses, "uri", "image/png")]
    [InlineData(OpenAIProviderNames.Responses, "uri", "application/pdf")]
    [InlineData(OpenAIProviderNames.Responses, "hosted", "application/pdf")]
    [InlineData(AzureOpenAIProviderNames.AzureOpenAI, "data", "audio/wav")]
    public async Task A_file_the_api_carries_is_sent(string providerName, string kind, string mediaType)
    {
        await using var server = await ScriptedAnswerServer.StartAsync(Answer);
        await using var services = Services(server.BaseAddress);
        using var client = Client(services, providerName);

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, [new TextContent("Read it."), File(kind, mediaType)])],
            cancellationToken: TestContext.Current.CancellationToken);

        server.Bodies.ShouldHaveSingleItem().ToJsonString().ShouldContain(Base64Marker);
    }

    [Theory]
    [InlineData(OpenAIProviderNames.ChatCompletions)]
    [InlineData(OpenAIProviderNames.Responses)]
    public async Task A_file_of_an_earlier_turn_or_a_context_provider_goes_as_a_note(string providerName)
    {
        await using var server = await ScriptedAnswerServer.StartAsync(Answer);
        await using var services = Services(server.BaseAddress);
        using var client = Client(services, providerName);
        var stored = new ChatMessage(ChatRole.User, [File("data", "audio/ogg")])
            .WithAgentRequestMessageSource(AgentRequestMessageSourceType.ChatHistory);
        var context = new ChatMessage(ChatRole.User, [File("uri", "text/html")])
            .WithAgentRequestMessageSource(AgentRequestMessageSourceType.AIContextProvider);

        await client.GetResponseAsync(
            [stored, context, new ChatMessage(ChatRole.User, "And now?")],
            cancellationToken: TestContext.Current.CancellationToken);

        var sent = Texts(server.Bodies.ShouldHaveSingleItem()).ToList();
        sent.ShouldContain("[The attachment \"voice.bin\" of type audio/ogg is not included: this model cannot read it.]", StringComparer.Ordinal);
        sent.ShouldContain("[An attachment of type text/html is not included: this model cannot read it.]", StringComparer.Ordinal);
        sent.ShouldContain("And now?", StringComparer.Ordinal);
        server.Bodies.Single().ToJsonString().ShouldNotContain(Base64Marker);
        stored.Contents[0].ShouldBeOfType<DataContent>("the stored message is not changed");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task A_run_with_such_a_file_fails_with_its_own_error(bool harness, bool compaction)
    {
        await using var server = await ScriptedAnswerServer.StartAsync(Answer);
        var agent = Agent(OpenAIProviderNames.Responses) with
        {
            Harness = harness ? new HarnessSettings() : null,
            Compaction = compaction
                ? new CompactionSettings { Strategy = CompactionStrategyKind.SlidingWindow, TriggerMessages = 40, MinimumPreservedTurns = 3 }
                : null,
        };
        await using var host = await StartAsync(server.BaseAddress, agent);
        var attachment = await UploadOggAsync(host);

        using var buffered = await RunAsync(host, new AgentRunRequest { Message = "Transcribe it.", AttachmentIds = [attachment] });
        var problem = await TraconTestHost.ReadJsonAsync(buffered);

        buffered.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, problem.ToString());
        problem.GetProperty("errorType").GetString().ShouldBe("attachment_unsupported");

        using var streamed = await host.Client.PostAsJsonAsync(RunUri, new AgentRunRequest { Message = "Transcribe it.", AttachmentIds = [attachment] });
        var stream = await streamed.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        stream.ShouldContain("attachment_unsupported");
        server.Bodies.ShouldBeEmpty();

        var runs = await host.Services.GetRequiredService<IRunStore>().QueryRunsAsync(new RunQuery(), TestContext.Current.CancellationToken);
        runs.Count.ShouldBe(2);
        runs.ShouldAllBe(static run => run.Status == RunStatus.Failed
            && run.Error!.Type == "attachment_unsupported"
            && run.Error.Class == RunErrorClass.Unknown);
    }

    [Fact]
    public async Task The_next_link_of_the_fallback_chain_reads_the_file_and_a_later_turn_gets_a_note()
    {
        await using var server = await ScriptedAnswerServer.StartAsync(Answer);
        await using var host = await StartAsync(server.BaseAddress, Agent(OpenAIProviderNames.Responses, new ModelFallback { Provider = "echo", Model = "echo-1" }));

        await The_history_scenario(host, server);
    }

    [Fact]
    public async Task The_note_is_the_same_for_a_history_stored_in_sqlite()
    {
        using var database = new TempSqliteDatabase("attachment-note");
        await using var server = await ScriptedAnswerServer.StartAsync(Answer);
        await using var host = await StartAsync(
            server.BaseAddress,
            Agent(OpenAIProviderNames.Responses, new ModelFallback { Provider = "echo", Model = "echo-1" }),
            builder => builder.UseSqlite(database.ConnectionString));

        await The_history_scenario(host, server);
    }

    [Theory]
    [InlineData(OpenAIProviderNames.Responses, OpenAIProviderNames.ChatCompletions, "ogg", false, "attachment_unsupported")]
    [InlineData(OpenAIProviderNames.Responses, OpenAIProviderNames.ChatCompletions, "ogg", true, "attachment_unsupported")]
    [InlineData(OpenAIProviderNames.Responses, OpenAIProviderNames.ChatCompletions, "wav", false, "provider_unavailable")]
    [InlineData(OpenAIProviderNames.Responses, OpenAIProviderNames.ChatCompletions, "wav", true, "provider_unavailable")]
    [InlineData(OpenAIProviderNames.ChatCompletions, OpenAIProviderNames.Responses, "wav", false, "provider_unavailable")]
    [InlineData(OpenAIProviderNames.ChatCompletions, OpenAIProviderNames.Responses, "wav", true, "provider_unavailable")]
    public async Task A_chain_reports_the_refusal_only_when_no_link_failed_another_way(
        string primary,
        string fallback,
        string file,
        bool streaming,
        string errorType)
    {
        // A link that carries the file (wav on Chat Completions) fails upstream.
        await using var server = await ScriptedAnswerServer.StartAsync(context =>
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return Task.CompletedTask;
        });
        await using var host = await StartAsync(server.BaseAddress, Agent(primary, new ModelFallback { Provider = fallback, Model = "m" }));
        var attachment = string.Equals(file, "ogg", StringComparison.Ordinal)
            ? await UploadOggAsync(host)
            : await UploadAsync(host, "wav", [.. "RIFF\0\0\0\0WAVE"u8]);
        var request = new AgentRunRequest { Message = "Transcribe it.", AttachmentIds = [attachment] };

        using var response = streaming
            ? await host.Client.PostAsJsonAsync(RunUri, request)
            : await RunAsync(host, request);
        await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        var run = (await host.Services.GetRequiredService<IRunStore>().QueryRunsAsync(new RunQuery(), TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem();
        run.Error!.Type.ShouldBe(errorType);
        (server.Bodies.Count == 0).ShouldBe(string.Equals(errorType, "attachment_unsupported", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_streamed_turn_moves_to_the_link_that_reads_the_file()
    {
        await using var server = await ScriptedAnswerServer.StartAsync(Answer);
        await using var host = await StartAsync(server.BaseAddress, Agent(OpenAIProviderNames.Responses, new ModelFallback { Provider = "echo", Model = "echo-1" }));
        var attachment = await UploadOggAsync(host);

        using var response = await host.Client.PostAsJsonAsync(RunUri, new AgentRunRequest { Message = "Transcribe it.", AttachmentIds = [attachment] });
        var stream = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        stream.ShouldNotContain("event: error");
        stream.ShouldContain("event: done");
        server.Bodies.ShouldBeEmpty();
        (await host.Services.GetRequiredService<IRunStore>().QueryRunsAsync(new RunQuery(), TestContext.Current.CancellationToken))
            .ShouldHaveSingleItem().Status.ShouldBe(RunStatus.Completed);
    }

    [Fact]
    public async Task A_session_goes_on_after_a_refused_turn()
    {
        await using var server = await ScriptedAnswerServer.StartAsync(Answer);
        await using var host = await StartAsync(server.BaseAddress, Agent(OpenAIProviderNames.Responses));
        var attachment = await UploadOggAsync(host);

        using var refused = await RunAsync(host, new AgentRunRequest { Message = "Transcribe it.", SessionId = "after-refusal", AttachmentIds = [attachment] });
        refused.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        using var next = await RunAsync(host, new AgentRunRequest { Message = "Never mind.", SessionId = "after-refusal" });

        next.StatusCode.ShouldBe(HttpStatusCode.OK, await next.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        server.Bodies.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_loop_judge_that_quotes_the_input_gets_a_note_instead_of_a_refusal()
    {
        // The judge of an aiJudge loop sends the input, its files included, as a message of its own.
#pragma warning disable MAAI001 // The loop evaluators are marked experimental.
        const string Done = AIJudgeLoopEvaluator.DoneVerdictMarker;
#pragma warning restore MAAI001
        await using var server = await ScriptedAnswerServer.StartAsync(context => context.Response.WriteAsync(
            Responses.Replace("\"ok\"", "\"" + Done + "\"", StringComparison.Ordinal),
            context.RequestAborted));
        var agent = Agent("echo") with
        {
            Harness = new HarnessSettings
            {
                Loop = new LoopSettings { Criteria = [new LoopCriterion { Kind = "aiJudge", JudgeCriteria = ["It answers."] }], MaxIterations = 3 },
            },
        };
        await using var host = await StartAsync(
            server.BaseAddress,
            agent,
            builder => builder.AddModelRunJudge(static options => options.Model = new ModelBinding { Provider = OpenAIProviderNames.Responses, Model = "m" }));
        var attachment = await UploadOggAsync(host);

        using var response = await RunAsync(host, new AgentRunRequest { Message = "Transcribe it.", AttachmentIds = [attachment] });

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var sent = server.Bodies.ShouldHaveSingleItem().ToJsonString();
        sent.ShouldContain("of type audio/ogg is not included");
        sent.ShouldNotContain(Base64Marker);
    }

    [Fact]
    public async Task A_message_a_context_provider_adds_after_the_input_is_not_an_answer()
    {
        await using var server = await ScriptedAnswerServer.StartAsync(Answer);
        await using var host = await StartAsync(
            server.BaseAddress,
            Agent(OpenAIProviderNames.Responses) with { ExtensionNames = ["memory"] },
            builder => builder.AddAgentExtension("memory", static context =>
            {
                if (context.ChatAgentOptions is { } chat)
                {
                    chat.AIContextProviders = [.. chat.AIContextProviders ?? [], new ExampleReply()];
                }
            }));
        var attachment = await UploadOggAsync(host);

        using var response = await RunAsync(host, new AgentRunRequest { Message = "Transcribe it.", AttachmentIds = [attachment] });

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        server.Bodies.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_client_that_holds_the_history_gets_a_note_for_an_earlier_turn_and_a_refusal_for_the_new_one()
    {
        await using var server = await ScriptedAnswerServer.StartAsync(Answer);
        await using var host = await StartAsync(server.BaseAddress, Agent(OpenAIProviderNames.Responses));
        // The server reads the type from the bytes, so the clip has to look like one.
        var clip = Convert.ToBase64String([.. "RIFF\0\0\0\0WAVE"u8, .. Encoding.ASCII.GetBytes(Marker)]);
        var audio = new { type = "input_audio", input_audio = new { data = clip, format = "wav" } };

        using var later = await host.Client.PostAsJsonAsync(
            new Uri("/tracon/v1/chat/completions", UriKind.Relative),
            new
            {
                model = "reader",
                messages = new object[]
                {
                    new { role = "user", content = new object[] { audio } },
                    new { role = "assistant", content = "It says hello." },
                    new { role = "user", content = "Thanks." },
                },
            });

        later.StatusCode.ShouldBe(HttpStatusCode.OK, await later.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var sent = server.Bodies.ShouldHaveSingleItem().ToJsonString();
        sent.ShouldContain("of type audio/wav is not included");
        sent.ShouldNotContain(clip[..16]);

        using var now = await host.Client.PostAsJsonAsync(
            new Uri("/tracon/v1/chat/completions", UriKind.Relative),
            new
            {
                model = "reader",
                messages = new object[]
                {
                    new { role = "user", content = "Hi." },
                    new { role = "assistant", content = "Hello." },
                    new { role = "user", content = new object[] { audio } },
                },
            });

        var refused = await now.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        now.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, refused);
        refused.ShouldContain("attachment_unsupported");
        server.Bodies.Count.ShouldBe(1);
    }

    /// <summary>A context provider that adds an example reply after the input, as some memory providers do.</summary>
    private sealed class ExampleReply : AIContextProvider
    {
        protected override ValueTask<AIContext> ProvideAIContextAsync(InvokingContext context, CancellationToken cancellationToken = default)
            => new(new AIContext { Messages = [new ChatMessage(ChatRole.Assistant, "An example of a good answer.")] });
    }

    private static async Task The_history_scenario(TraconTestHost host, ScriptedAnswerServer server)
    {
        var attachment = await UploadOggAsync(host);

        using var first = await RunAsync(host, new AgentRunRequest { Message = "Transcribe it.", SessionId = "voice", AttachmentIds = [attachment] });
        var answered = await first.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        first.StatusCode.ShouldBe(HttpStatusCode.OK, answered);
        server.Bodies.ShouldBeEmpty("the primary refused the turn before it sent anything");

        var store = host.Services.GetRequiredService<IRunStore>();
        var run = (await store.QueryRunsAsync(new RunQuery(), TestContext.Current.CancellationToken)).ShouldHaveSingleItem();
        run.Status.ShouldBe(RunStatus.Completed);
        var used = new List<RunEvent>();

        await foreach (var recorded in store.ReadEventsAsync(run.Id, cancellationToken: TestContext.Current.CancellationToken))
        {
            used.Add(recorded);
        }

        used.Where(static recorded => recorded.Type == RunEventType.ModelFallbackUsed).ShouldHaveSingleItem()
            .Payload.ShouldNotBeNull().ToString().ShouldContain("\"reason\":\"attachment_unsupported\"");

        using var second = await RunAsync(host, new AgentRunRequest { Message = "Summarize what I sent.", SessionId = "voice" });

        second.StatusCode.ShouldBe(HttpStatusCode.OK, await second.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var sent = server.Bodies.ShouldHaveSingleItem();
        Texts(sent).ShouldContain("[The attachment \"voice.ogg\" of type audio/ogg is not included: this model cannot read it.]", StringComparer.Ordinal);
        sent.ToJsonString().ShouldNotContain(Base64Marker);
    }

    private static Task Answer(HttpContext context)
        => context.Response.WriteAsync(
            context.Request.Path.Value!.EndsWith("/responses", StringComparison.Ordinal) ? Responses : Chat,
            context.RequestAborted);

    private static AIContent File(string kind, string mediaType) => kind switch
    {
        "data" => new DataContent(Encoding.ASCII.GetBytes(Marker), mediaType) { Name = "voice.bin" },
        "uri" => new UriContent(new Uri("https://files.example/" + Base64Marker), mediaType),
        _ => new HostedFileContent("file-" + Base64Marker) { MediaType = mediaType },
    };

    private static IEnumerable<string> Texts(JsonNode? node)
        => node switch
        {
            JsonObject owner => owner.SelectMany(static pair => Texts(pair.Value)),
            JsonArray list => list.SelectMany(Texts),
            JsonValue value when value.TryGetValue<string>(out var text) => [text],
            _ => [],
        };

    private static ServiceProvider Services(Uri endpoint)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTracon()
            .UseOpenAI("test-key", options =>
            {
                options.Endpoint = endpoint;
                options.EnableResponsesSurface = true;
            })
            .UseAzureOpenAI(endpoint, "test-key");

        return services.BuildServiceProvider();
    }

    private static IChatClient Client(ServiceProvider services, string providerName)
        => services.GetServices<IModelProvider>()
            .Single(candidate => string.Equals(candidate.Name, providerName, StringComparison.Ordinal))
            .CreateChatClient(new ModelBinding { Provider = providerName, Model = "m" });

    private static AgentDefinition Agent(string provider, params ModelFallback[] fallbacks) => new()
    {
        Name = "reader",
        Instructions = "Answer.",
        Model = new ModelBinding { Provider = provider, Model = "m", Fallbacks = [.. fallbacks] },
        Origin = AgentDefinitionOrigin.Code,
    };

    private static Task<TraconTestHost> StartAsync(Uri endpoint, AgentDefinition agent, Action<ITraconBuilder>? configure = null)
        => TraconTestHost.StartAsync(builder =>
        {
            builder
                .UseOpenAI("test-key", options =>
                {
                    options.Endpoint = endpoint;
                    options.EnableResponsesSurface = true;
                    options.MaxRetries = 0;
                })
                .AddAgent(agent);
            configure?.Invoke(builder);
        });

    private static async Task<HttpResponseMessage> RunAsync(TraconTestHost host, AgentRunRequest run)
    {
        // An idempotency key makes the run a buffered one.
        using var request = new HttpRequestMessage(HttpMethod.Post, RunUri) { Content = JsonContent.Create(run) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));

        return await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static Task<Guid> UploadOggAsync(TraconTestHost host)
        => UploadAsync(host, "ogg", [.. "OggS"u8, .. Encoding.ASCII.GetBytes(Marker)]);

    private static async Task<Guid> UploadAsync(TraconTestHost host, string extension, byte[] data)
    {
        using var content = new MultipartFormDataContent { { new ByteArrayContent(data), "file", "voice." + extension } };
        using var uploaded = await host.Client.PostAsync(new Uri("/tracon/api/attachments", UriKind.Relative), content);
        var body = await TraconTestHost.ReadJsonAsync(uploaded);
        uploaded.IsSuccessStatusCode.ShouldBeTrue(body.ToString());

        return body.GetProperty("id").GetGuid();
    }
}
