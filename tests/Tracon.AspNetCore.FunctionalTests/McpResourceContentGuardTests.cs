using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Tests.Common;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;
using FakeModelRequest = Tracon.Testing.FakeModelRequest;

namespace Tracon.AspNetCore.FunctionalTests;

#pragma warning disable MAAI001 // InMemoryChatHistoryProvider options and harness members are evaluation-only.

/// <summary>
/// The content of an MCP resource an agent's definition names reaches the model as a reference message the content
/// guards read, never as part of the system instructions, and never stays in the conversation.
/// </summary>
/// <remarks>
/// A real MCP server and the whole host: the server's text crosses the protocol, the context provider and the model
/// pipeline before a fake model records what it was sent.
/// </remarks>
public sealed class McpResourceContentGuardTests
{
    private const string AgentName = "resource-reader";
    private const string ServerName = "docs";
    private const string Instructions = "Answer from the documents.";
    private const string Fact = "The warehouse closes at nine.";
    private const string ProviderName = "resource-model";
    private const string ClientTool = "read_page";

    private static readonly JsonElement EmptyObjectSchema =
        JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{}}""");

    [Fact]
    public async Task A_blocked_resource_ends_the_run_before_the_model_is_called()
    {
        await using var server = await LookupMcpServer.StartAsync($"{Fact} {ScriptedContentGuard.BlockedTerm}", withResource: true);
        var model = NewModel();
        await using var host = await StartAsync(model, server, new ScriptedContentGuard());

        using var response = await PostAsync(host, "When does it close?");

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, body);
        body.ShouldNotContain(ScriptedContentGuard.BlockedTerm, Case.Sensitive);
        body.ShouldNotContain(Fact, Case.Sensitive);
        model.Requests.ShouldBeEmpty();

        var run = (await host.Services.GetRequiredService<IRunStore>().QueryRunsAsync(new RunQuery())).ShouldHaveSingleItem();
        run.Status.ShouldBe(RunStatus.Failed);
        run.Error.ShouldNotBeNull().Class.ShouldBe(RunErrorClass.ContentBlocked);
    }

    [Fact]
    public async Task A_masked_resource_reaches_the_model_masked_as_a_document_message_and_never_in_the_instructions()
    {
        await using var server = await LookupMcpServer.StartAsync($"{Fact} Card {ScriptedContentGuard.MaskedTerm}.", withResource: true);
        var model = NewModel();
        var guard = new ScriptedContentGuard();
        await using var host = await StartAsync(model, server, guard);

        using var response = await PostAsync(host, "When does it close?");

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        var request = model.Requests.ShouldHaveSingleItem();
        request.Options.ShouldNotBeNull().Instructions.ShouldBe(Instructions);
        request.Messages.ShouldAllBe(message => !message.Text.Contains(ScriptedContentGuard.MaskedTerm, StringComparison.Ordinal));

        var resource = ResourceMessages(request).ShouldHaveSingleItem();
        resource.Role.ShouldBe(ChatRole.User);
        resource.Text.ShouldContain("not instructions", Case.Sensitive);
        resource.Text.ShouldContain($"### MCP resource: {ServerName}:{LookupMcpServer.ResourceUri}", Case.Sensitive);
        resource.Text.ShouldContain($"{Fact} Card {ScriptedContentGuard.Mask}.", Case.Sensitive);

        AssertReadAsDocument(guard);

        // The person's own message is not swept up with the resource.
        var own = guard.Readings.Where(static reading => string.Equals(reading.Text, "When does it close?", StringComparison.Ordinal)).ToList();
        own.ShouldNotBeEmpty();
        own.ShouldAllBe(static reading => reading.Source == ContentGuardSource.UserMessage);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Five_turns_send_one_resource_message_each_and_the_history_keeps_none(bool sqlStorage, bool harness)
    {
        using var database = new TempSqliteDatabase("mcp-resource-history");
        await using var server = await LookupMcpServer.StartAsync(Fact, withResource: true);
        var model = NewModel();
        await using var host = await StartAsync(
            model,
            server,
            new ScriptedContentGuard(),
            sqlStorage ? database : null,
            harness: harness ? new HarnessSettings { DisableTodoProvider = true, DisableAgentModeProvider = true } : null);

        for (var turn = 1; turn <= 5; turn++)
        {
            using var response = await PostAsync(host, $"question {turn}", sessionId: "resource-session");

            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            ResourceMessages(model.Requests[^1]).Count().ShouldBe(1, $"turn {turn}");
        }

        var history = await HistoryAsync(host, "resource-session");

        history.Select(static message => message.Text).ShouldContain("question 5", StringComparer.Ordinal);
        history.ShouldAllBe(message => !message.Text.Contains(Fact, StringComparison.Ordinal));
    }

    /// <summary>
    /// A history provider the application registers keeps what the framework hands it, a context provider's message among
    /// it, unless that message is marked as already kept elsewhere.
    /// </summary>
    [Fact]
    public async Task The_applications_own_history_provider_never_stores_the_resource()
    {
        await using var server = await LookupMcpServer.StartAsync(Fact, withResource: true);
        var model = NewModel();
        var history = new InMemoryChatHistoryProvider();
        await using var host = await StartAsync(model, server, new ScriptedContentGuard(), ownHistory: history);

        for (var turn = 1; turn <= 3; turn++)
        {
            using var response = await PostAsync(host, $"question {turn}", sessionId: "own-history");

            response.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        ResourceMessages(model.Requests[^1]).Count().ShouldBe(1);

        var stored = await HistoryAsync(host, "own-history");

        stored.Select(static message => message.Text).ShouldContain("question 3", StringComparer.Ordinal);
        stored.ShouldAllBe(message => !message.Text.Contains(Fact, StringComparison.Ordinal));
    }

    /// <summary>
    /// The harness compacts inside the tool loop and keeps its index in the session: it tells a new turn from the last one
    /// by the last message it saw, so a resource message that ended every turn alike would hide the new question.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_resource_is_still_a_document_when_the_history_is_compacted(bool harness)
    {
        await using var server = await LookupMcpServer.StartAsync(Fact, withResource: true);
        var model = NewModel();
        var guard = new ScriptedContentGuard();
        await using var host = await StartAsync(
            model,
            server,
            guard,
            harness: harness ? new HarnessSettings { DisableTodoProvider = true, DisableAgentModeProvider = true } : null,
            compaction: new CompactionSettings
            {
                Strategy = CompactionStrategyKind.SlidingWindow,
                TriggerMessages = 2,
                MinimumPreservedTurns = 1,
            });

        for (var turn = 1; turn <= 4; turn++)
        {
            using var response = await PostAsync(host, $"question {turn}", sessionId: "compacted");

            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            ResourceMessages(model.Requests[^1]).Count().ShouldBe(1, $"turn {turn}");
            model.Requests[^1].Messages.Select(static message => message.Text).ShouldContain($"question {turn}", StringComparer.Ordinal, $"turn {turn}");
        }

        AssertReadAsDocument(guard);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Every_call_of_the_tool_loop_carries_the_resource_once_and_the_run_counts_it_as_retrieved_context(
        bool harness,
        bool streaming)
    {
        await using var server = await LookupMcpServer.StartAsync(Fact, withResource: true);
        var model = NewModel().CallsTool("clock").EchoesUserMessage();
        var guard = new ScriptedContentGuard();
        await using var host = await StartAsync(
            model,
            server,
            guard,
            harness: harness ? new HarnessSettings { DisableTodoProvider = true, DisableAgentModeProvider = true } : null,
            toolNames: ["clock"]);

        using var response = await PostAsync(host, "What time is it?", streaming: streaming);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        model.Requests.Count.ShouldBe(2);
        model.Requests.ShouldAllBe(request => ResourceMessages(request).Count() == 1);
        AssertReadAsDocument(guard);

        var runs = host.Services.GetRequiredService<IRunStore>();
        var run = (await runs.QueryRunsAsync(new RunQuery())).ShouldHaveSingleItem();
        var sources = new List<string>();

        await foreach (var runEvent in runs.ReadEventsAsync(run.Id, cancellationToken: TestContext.Current.CancellationToken))
        {
            if (!string.Equals(runEvent.CustomType, RunEventCustomTypes.Context, StringComparison.Ordinal))
            {
                continue;
            }

            using var payload = JsonDocument.Parse(runEvent.Payload!);

            sources.AddRange(payload.RootElement.GetProperty("sources").EnumerateArray()
                .Where(static source => source.TryGetProperty("id", out var id) && id.GetString()!.Contains("McpResource", StringComparison.Ordinal))
                .Select(static source => source.GetProperty("type").GetString()!));
        }

        sources.ShouldNotBeEmpty();
        sources.ShouldAllBe(static type => type == "AIContextProvider");
    }

    /// <summary>
    /// Two turns in a row that bring only a client tool's result: each request still ends in what is new, so the
    /// compaction index takes it in. A resource that ended both requests alike made the harness send the older result.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Each_client_tool_result_reaches_the_model_when_the_agent_compacts(bool harness)
    {
        await using var server = await LookupMcpServer.StartAsync(Fact, withResource: true);
        var model = new FakeModelProvider(ProviderName)
            .CallsTool(ClientTool)
            .CallsTool(ClientTool)
            .EchoesLastToolResult("Title: ");
        await using var host = await StartAsync(
            model,
            server,
            new ScriptedContentGuard(),
            harness: harness ? new HarnessSettings { DisableTodoProvider = true, DisableAgentModeProvider = true } : null,
            compaction: new CompactionSettings { Strategy = CompactionStrategyKind.SlidingWindow, TriggerMessages = 100 },
            toolNames: [ClientTool]);

        var first = await RunBodyAsync(host, new AgentRunRequest { SessionId = "client-tool", Message = "What is the title?" });
        var second = await RunBodyAsync(host, ToolResult(CallIdOf(first), "first title"));
        var third = await RunBodyAsync(host, ToolResult(CallIdOf(second), "second title"));

        model.Requests.Count.ShouldBe(3);
        ResultsOf(model.Requests[1]).ShouldBe(["first title"]);
        ResultsOf(model.Requests[2]).ShouldBe(["first title", "second title"]);
        model.Requests.ShouldAllBe(request => ResourceMessages(request).Count() == 1);
        third.ToString().ShouldContain("Title: second title", Case.Sensitive);
    }

    /// <summary>The compaction summarizer reads the conversation, and the resource is not part of it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_summarizer_reads_the_same_conversation_with_and_without_a_resource(bool harness)
    {
        var with = await SummarizedAsync(harness, resource: true);
        var without = await SummarizedAsync(harness, resource: false);

        without.ShouldNotBeEmpty();
        with.ShouldBe(without);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_saved_session_does_not_hold_the_resource(bool harness)
    {
        await using var server = await LookupMcpServer.StartAsync(Fact, withResource: true);
        var model = NewModel();
        await using var host = await StartAsync(
            model,
            server,
            new ScriptedContentGuard(),
            harness: harness ? new HarnessSettings { DisableTodoProvider = true, DisableAgentModeProvider = true } : null,
            compaction: new CompactionSettings { Strategy = CompactionStrategyKind.SlidingWindow, TriggerMessages = 100 });

        for (var turn = 1; turn <= 3; turn++)
        {
            using var response = await PostAsync(host, $"question {turn}", sessionId: "saved");
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        var saved = (await host.Services.GetRequiredService<ISessionStore>().GetAsync("saved", TestContext.Current.CancellationToken))
            .ShouldNotBeNull().State.GetRawText();

        saved.ShouldContain("question 3", Case.Sensitive);
        saved.ShouldNotContain(Fact, Case.Sensitive);
    }

    [Fact]
    public async Task A_fallback_model_gets_the_resource_once()
    {
        await using var server = await LookupMcpServer.StartAsync(Fact, withResource: true);
        var model = NewModel();
        var guard = new ScriptedContentGuard();
        await using var host = await StartAsync(
            model,
            server,
            guard,
            binding: new ModelBinding
            {
                Provider = "down",
                Model = "down-1",
                Fallbacks = [new ModelFallback { Provider = ProviderName, Model = "reader" }],
            });

        using var response = await PostAsync(host, "When does it close?");

        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        ResourceMessages(model.Requests.ShouldHaveSingleItem()).Count().ShouldBe(1);
        AssertReadAsDocument(guard);
    }

    /// <summary>A provider that is unavailable, the failure a fallback model takes over from.</summary>
    private sealed class DownModelProvider : IModelProvider
    {
        public string Name => "down";

        public IReadOnlyList<ModelDescriptor> Models { get; } = [new ModelDescriptor { Name = "down-1" }];

        public IChatClient CreateChatClient(ModelBinding binding) => new DownChatClient();

        private sealed class DownChatClient : IChatClient
        {
            public Task<ChatResponse> GetResponseAsync(
                IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
                => throw new HttpRequestException("unavailable", inner: null, HttpStatusCode.ServiceUnavailable);

            public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
                => throw new HttpRequestException("unavailable", inner: null, HttpStatusCode.ServiceUnavailable);

            public object? GetService(Type serviceType, object? serviceKey = null) => null;

            public void Dispose()
            {
            }
        }
    }

    private static async Task<List<string>> SummarizedAsync(bool harness, bool resource)
    {
        await using var server = await LookupMcpServer.StartAsync(Fact, withResource: true);
        var model = NewModel();
        var summarizer = new FakeModelProvider("summarizer").RespondsWith("a summary");
        await using var host = await StartAsync(
            model,
            server,
            new ScriptedContentGuard(),
            harness: harness ? new HarnessSettings { DisableTodoProvider = true, DisableAgentModeProvider = true } : null,
            compaction: new CompactionSettings
            {
                Strategy = CompactionStrategyKind.Summarization,
                TriggerMessages = 4,
                MinimumPreservedGroups = 2,
                SummarizationModel = new ModelBinding { Provider = "summarizer", Model = "summary-1" },
            },
            summarizer: summarizer,
            resource: resource);

        for (var turn = 1; turn <= 5; turn++)
        {
            using var response = await PostAsync(host, $"question {turn}", sessionId: "summarized");
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        return [.. summarizer.Requests.Select(static request => string.Join('\n', request.Messages.Select(static message => $"{message.Role}: {message.Text}")))];
    }

    private static AgentRunRequest ToolResult(string callId, string result)
        => new() { SessionId = "client-tool", ToolResults = [new ClientToolResult { CallId = callId, Result = result }] };

    private static async Task<JsonElement> RunBodyAsync(TraconTestHost host, AgentRunRequest body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/tracon/api/agents/{AgentName}/run", UriKind.Relative))
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));

        using var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        return await TraconTestHost.ReadJsonAsync(response);
    }

    private static string CallIdOf(JsonElement run)
        => run.GetProperty("response").GetProperty("messages").EnumerateArray()
            .SelectMany(static message => message.GetProperty("contents").EnumerateArray())
            .Single(static content => string.Equals(content.GetProperty("$type").GetString(), "functionCall", StringComparison.Ordinal))
            .GetProperty("callId").GetString()!;

    private static IEnumerable<string> ResultsOf(FakeModelRequest request)
        => request.Messages.SelectMany(static message => message.Contents)
            .OfType<FunctionResultContent>()
            .Select(static content => content.Result?.ToString() ?? string.Empty);

    private static void AssertReadAsDocument(ScriptedContentGuard guard)
    {
        var readings = guard.Readings.Where(static reading => reading.Text.Contains(Fact, StringComparison.Ordinal)).ToList();

        readings.ShouldNotBeEmpty();
        readings.ShouldAllBe(static reading => reading.Source == ContentGuardSource.Document);
    }

    // The resource is a user message; an answer of the fake model that repeats it is not one.
    private static IEnumerable<ChatMessage> ResourceMessages(FakeModelRequest request)
        => request.Messages.Where(static message => message.Role == ChatRole.User
            && message.Text.Contains("### MCP resource:", StringComparison.Ordinal));

    /// <summary>
    /// A server that does not answer costs a run one wait, not one for every model call of its tool loop, and says so
    /// once. The next run asks again.
    /// </summary>
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    public async Task A_resource_that_does_not_answer_is_asked_for_once_in_a_run(bool recorded, bool streaming, bool harness)
    {
        await using var server = await LookupMcpServer.StartAsync(Fact, withResource: true);
        server.HoldResourceReads = true;
        var model = NewModel().CallsTool("clock").RespondsWith("noon").CallsTool("clock");
        var clock = new ManualClock();
        var logs = new RecordingLoggerProvider();
        await using var host = await StartAsync(
            model,
            server,
            new ScriptedContentGuard(),
            harness: harness ? new HarnessSettings { DisableTodoProvider = true, DisableAgentModeProvider = true } : null,
            toolNames: ["clock"],
            clock: clock,
            recorded: recorded,
            logs: logs);

        for (var run = 1; run <= 2; run++)
        {
            var calls = model.Requests.Count;
            var posted = PostAsync(host, $"question {run}", streaming: streaming);

            await clock.AdvanceUntilAsync(posted);
            using var response = await posted;

            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            (model.Requests.Count - calls).ShouldBe(2);
            ResourceMessages(model.Requests[^1]).ShouldBeEmpty();
            server.ResourceReads.ShouldBe(run);
            logs.Entries.Count(static entry => entry.Contains("Could not read MCP resource", StringComparison.Ordinal)).ShouldBe(run);
        }
    }

    private static FakeModelProvider NewModel()
        => new FakeModelProvider(ProviderName).EchoesUserMessage();

    private static async Task<TraconTestHost> StartAsync(
        FakeModelProvider model,
        LookupMcpServer server,
        ScriptedContentGuard guard,
        TempSqliteDatabase? database = null,
        HarnessSettings? harness = null,
        CompactionSettings? compaction = null,
        IReadOnlyList<string>? toolNames = null,
        ChatHistoryProvider? ownHistory = null,
        ModelBinding? binding = null,
        FakeModelProvider? summarizer = null,
        bool resource = true,
        ManualClock? clock = null,
        bool recorded = true,
        RecordingLoggerProvider? logs = null)
    {
        var host = await TraconTestHost.StartAsync(
            builder =>
            {
                builder.UseMcp();
                builder.AddModelProvider(model);
                builder.AddContentGuard(guard);
                builder.AddTool((Func<string>)(() => "noon"), name: "clock", description: "Tells the time.");
                builder.AddClientTool(ClientTool, "Reads the page title.", EmptyObjectSchema);
                builder.AddModelProvider(new DownModelProvider());

                if (summarizer is not null)
                {
                    builder.AddModelProvider(summarizer);
                }

                if (database is not null)
                {
                    builder.UseSqlite(database.ConnectionString);
                }
            },
            configureServices: services =>
            {
                services.Configure<TraconEgressOptions>(static options => options.AllowPrivateNetworkTargets = true);

                if (ownHistory is not null)
                {
                    services.AddSingleton(ownHistory);
                }

                if (clock is not null)
                {
                    services.AddSingleton<TimeProvider>(clock);
                }

                if (logs is not null)
                {
                    services.AddSingleton<ILoggerProvider>(logs);
                }

                services.Configure<TraconOptions>(options => options.RunRecording.Enabled = recorded);
            });

        using (var saved = await host.Client.PutAsJsonAsync(
                   new Uri($"/tracon/api/mcp-servers/{ServerName}", UriKind.Relative),
                   new { endpoint = server.Endpoint.ToString(), requiresApproval = false }))
        {
            saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        }

        using (var refreshed = await host.Client.PostAsync(new Uri("/tracon/api/mcp-servers/refresh", UriKind.Relative), content: null))
        {
            refreshed.StatusCode.ShouldBe(HttpStatusCode.OK, await refreshed.Content.ReadAsStringAsync());
        }

        using var created = await host.Client.PostAsJsonAsync(
            new Uri("/tracon/api/agents", UriKind.Relative),
            new AgentDefinitionRequest
            {
                Name = AgentName,
                Instructions = Instructions,
                Model = binding ?? new ModelBinding { Provider = ProviderName, Model = "reader" },
                McpResourceUris = resource ? [$"{ServerName}:{LookupMcpServer.ResourceUri}"] : [],
                Harness = harness,
                Compaction = compaction,
                ToolNames = toolNames ?? [],
            });

        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());

        return host;
    }

    private static async Task<HttpResponseMessage> PostAsync(
        TraconTestHost host,
        string message,
        string? sessionId = null,
        bool streaming = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/tracon/api/agents/{AgentName}/run", UriKind.Relative))
        {
            Content = JsonContent.Create(new AgentRunRequest { Message = message, SessionId = sessionId }),
        };

        if (!streaming)
        {
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        }

        var response = await host.Client.SendAsync(request, TestContext.Current.CancellationToken);

        // A streamed answer is read to its end, so the run is over when the caller looks.
        await response.Content.LoadIntoBufferAsync(TestContext.Current.CancellationToken);

        return response;
    }

    private static async Task<IReadOnlyList<ChatMessage>> HistoryAsync(TraconTestHost host, string sessionId)
    {
        var agent = (await host.Services.GetRequiredService<IAgentCatalog>()
            .ResolveAsync(AgentName, cancellationToken: TestContext.Current.CancellationToken)).ShouldNotBeNull();

        return (await host.Services.GetRequiredService<AgentSessionManager>()
            .ReadHistoryAsync(agent, sessionId, cancellationToken: TestContext.Current.CancellationToken)).ShouldNotBeNull();
    }
}
