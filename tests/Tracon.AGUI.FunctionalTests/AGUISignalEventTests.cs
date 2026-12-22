using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AGUI.Abstractions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Tracon.AGUI.FunctionalTests.Infrastructure;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Testing;
using Tracon.Tests.Common;
using Tracon.Tests.Shared;

namespace Tracon.AGUI.FunctionalTests;

/// <summary>
/// The run's live signals reach an AG-UI front end as <c>CUSTOM</c> events: citations, hosted content, the context
/// breakdown and an MCP tool's progress, each while the run goes on.
/// </summary>
public sealed class AGUISignalEventTests
{
    private const string Agent = "signal-agent";

    [Fact]
    public async Task A_citation_is_a_custom_event_after_run_started_with_the_recorded_payload()
    {
        await using var host = await StartScriptedAsync([Cited("the answer")]);

        var response = await host.RunAsync(Agent, AGUIInputs.User("t-cite", "go"));

        var citation = Custom(response, "tracon.citation").ShouldHaveSingleItem();
        var value = citation.Value!.Value;
        value.GetProperty("text").GetString().ShouldBe("citation: web_search");
        value.GetProperty("payload").GetProperty("url").GetString().ShouldBe("https://docs.example.com", "the record keeps the host only");
        value.GetProperty("payload").GetProperty("title").GetString().ShouldBe("Release notes");
        citation.RawEvent.ShouldBeNull();

        var events = response.Events.ToList();
        events[0].ShouldBeOfType<RunStartedEvent>();
        events.IndexOf(citation).ShouldBeGreaterThan(1, "after RUN_STARTED and the run event");
        events.IndexOf(citation).ShouldBeLessThan(events.FindIndex(static e => e is RunFinishedEvent));

        // The context breakdown of the same run, under its own name.
        var context = Custom(response, "tracon.context").ShouldHaveSingleItem();
        context.Value!.Value.GetProperty("payload").GetProperty("sources").GetArrayLength().ShouldBeGreaterThan(0);
        response.Body.ShouldNotContain("SECRET", Case.Sensitive);
    }

    [Fact]
    public async Task A_record_without_payloads_sends_a_null_payload()
    {
        await using var host = await StartScriptedAsync(
            [Cited("the answer")],
            services => services.Configure<TraconOptions>(static options => options.RunRecording.RecordToolPayloads = false));

        var response = await host.RunAsync(Agent, AGUIInputs.User("t-off", "go"));

        var value = Custom(response, "tracon.citation").ShouldHaveSingleItem().Value!.Value;
        value.GetProperty("payload").ValueKind.ShouldBe(JsonValueKind.Null);
        response.Body.ShouldNotContain("Release notes", Case.Sensitive, "nothing the record holds back reaches the front end as a signal");
    }

    [Fact]
    public async Task Hosted_content_is_a_content_event_and_the_converter_says_nothing_of_its_own()
    {
        await using var host = await StartScriptedAsync(
            [new WebSearchToolCallContent("ws-1") { Queries = ["release date"] }, new TextContent("found it")]);

        var response = await host.RunAsync(Agent, AGUIInputs.User("t-hosted", "go"));

        var content = Custom(response, "tracon.content").ShouldHaveSingleItem().Value!.Value;
        content.GetProperty("toolCallId").GetString().ShouldBe("ws-1");
        content.GetProperty("payload").GetProperty("type").GetString().ShouldBe("hosted_tool_call");

        // The converter emits no event of its own for a hosted tool call: this CUSTOM event is the only word of it.
        response.Types.ShouldNotContain("TOOL_CALL_START", StringComparer.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Content_that_is_not_a_hosted_call_never_reaches_the_front_end(bool recordPayloads)
    {
        // A provider's error text names its address and internal state; an error code, data and address types are no
        // more for a browser. Only a hosted tool call and its result are sent: everything else stays in the record.
        await using var host = await StartScriptedAsync(
            [
                new ErrorContent("SECRET-PROVIDER-ERROR at https://internal.example:8443") { ErrorCode = "upstream_503" },
                new DataContent(new byte[] { 1, 2, 3 }, "application/x-secret-type"),
                new UriContent("https://storage.example/SECRET-SIGNED-URL", "application/pdf"),
                new WebSearchToolCallContent("ws-1") { Queries = ["release date"] },
                new TextContent("found it"),
            ],
            services => services.Configure<TraconOptions>(options => options.RunRecording.RecordToolPayloads = recordPayloads));

        var response = await host.RunAsync(Agent, AGUIInputs.User("t-disclose", "go"));

        response.Types.ShouldContain("RUN_FINISHED", StringComparer.Ordinal);
        response.Body.ShouldNotContain("SECRET", Case.Sensitive, "not in any event of the stream");
        var content = Custom(response, "tracon.content").ShouldHaveSingleItem().Value!.Value;
        content.GetProperty("text").GetString().ShouldBe("web_search call");
        content.GetProperty("toolCallId").GetString().ShouldBe("ws-1");

        foreach (var hidden in new[] { "SECRET-PROVIDER-ERROR", "internal.example", "upstream_503", "x-secret-type", "SECRET-SIGNED-URL", "error", "clrType", "uri:", "data:image" })
        {
            string.Join('\n', response.Events.OfType<CustomEvent>().Select(static e => e.Value!.Value.GetRawText()))
                .ShouldNotContain(hidden, Case.Sensitive, hidden);
        }
    }

    [Fact]
    public async Task The_context_breakdown_names_no_source()
    {
        // The record's breakdown names each context provider; reading it takes the operator's run access, which a
        // browser front end does not have. It gets the counts alone.
        await using var host = await AGUITestHost.StartAsync(builder =>
        {
            builder.AddModelProvider(new FakeModelProvider("context-model").EchoesUserMessage());
            builder.AddAgentExtension("memory", static context =>
            {
#pragma warning disable MAAI001 // HarnessAgentOptions members are marked "evaluation purposes only"
                if (context.ChatAgentOptions is { } chat)
                {
                    chat.AIContextProviders = [.. chat.AIContextProviders ?? [], new SecretMemoryProvider(), new OtherMemoryProvider()];
                }
#pragma warning restore MAAI001
            });
            builder.AddAgent(new AgentDefinition
            {
                Name = Agent,
                Instructions = "Answer.",
                Model = new ModelBinding { Provider = "context-model", Model = "context" },
                ExtensionNames = ["memory"],
                Origin = AgentDefinitionOrigin.Code,
            });
        });

        var response = await host.RunAsync(Agent, AGUIInputs.User("t-context", "go"));

        var value = Custom(response, "tracon.context").ShouldHaveSingleItem().Value!.Value;
        var sources = value.GetProperty("payload").GetProperty("sources").EnumerateArray().ToList();
        sources.Select(static source => source.GetProperty("type").GetString()).ShouldBe(["AIContextProvider", "External"]);
        sources.Select(static source => source.GetProperty("count").GetInt32()).ShouldBe([3, 1]);
        sources.ShouldAllBe(static source => source.EnumerateObject().Count() == 2, "type and count only, no id");
        response.Body.ShouldNotContain("MemoryProvider", Case.Sensitive);
    }

    [Fact]
    public async Task The_names_follow_the_installation_prefix()
    {
        await using var host = await StartScriptedAsync(
            [Cited("the answer")],
            services => services.Configure<TraconOptions>(static options => options.Identity.ProtocolPrefix = "acme"));

        var response = await host.RunAsync(Agent, AGUIInputs.User("t-acme", "go"));

        Custom(response, "acme.citation").ShouldHaveSingleItem();
        Custom(response, "acme.context").ShouldHaveSingleItem();
        response.Events.OfType<CustomEvent>().ShouldAllBe(static e => e.Name.StartsWith("acme.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Tool_progress_reaches_the_front_end_while_the_tool_still_runs()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await ProgressMcpServer.StartAsync();
        server.Work = async call =>
        {
            await call.ReportAsync(1, 4, "quarter");
            await release.Task;

            return "done";
        };
        await using var host = await StartMcpAsync(server);

        using var request = RunRequest(AGUIInputs.User("t-progress", "go"));
        using var response = await host.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken));

        var seen = new List<string>();

        // The tool is held until this loop has read its progress, so a stream that waits for the tool times out here.
        while (!seen.Exists(static line => line.Contains("\"tracon.tool.progress\"", StringComparison.Ordinal)))
        {
            var line = await reader.ReadLineAsync(TestContext.Current.CancellationToken).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            line.ShouldNotBeNull($"the stream ended without the progress event: {string.Join('\n', seen)}");
            seen.Add(line);
        }

        release.SetResult();

        while (await reader.ReadLineAsync(TestContext.Current.CancellationToken) is { } line)
        {
            seen.Add(line);
        }

        var types = seen
            .Where(static line => line.StartsWith("data: ", StringComparison.Ordinal))
            .Select(static line => JsonDocument.Parse(line["data: ".Length..]).RootElement)
            .ToList();
        var progress = types.Single(static e => Named(e, "tracon.tool.progress")).GetProperty("value");
        progress.GetProperty("toolName").GetString().ShouldBe("progress_work");
        progress.GetProperty("payload").GetProperty("message").GetString().ShouldBe("quarter");

        var order = types.Select(static e => e.GetProperty("type").GetString()).ToList();
        var at = types.FindIndex(static e => Named(e, "tracon.tool.progress"));
        order.IndexOf("RUN_STARTED").ShouldBe(0);
        order.IndexOf("TOOL_CALL_RESULT").ShouldBeGreaterThan(at, "the progress came before the call ended");
        order[^1].ShouldBe("RUN_FINISHED");
    }

    /// <summary>A context provider whose identity names an internal source.</summary>
    private sealed class SecretMemoryProvider : AIContextProvider
    {
        protected override ValueTask<AIContext> ProvideAIContextAsync(InvokingContext context, CancellationToken cancellationToken = default)
            => new(new AIContext { Messages = [new ChatMessage(ChatRole.User, "one"), new ChatMessage(ChatRole.User, "two")] });
    }

    /// <summary>A second provider, so the counts of one source type are summed.</summary>
    private sealed class OtherMemoryProvider : AIContextProvider
    {
        protected override ValueTask<AIContext> ProvideAIContextAsync(InvokingContext context, CancellationToken cancellationToken = default)
            => new(new AIContext { Messages = [new ChatMessage(ChatRole.User, "three")] });
    }

    [Fact]
    public async Task A_front_end_that_stops_reading_keeps_only_the_newest_waiting_signals()
    {
        // The progress comes from a server nobody trusts. A front end that does not read must not make the endpoint
        // hold every report of every call: past a bound the oldest waiting signals are dropped, the record keeps all.
        const int Reports = 600;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var message = new string('m', 2000);
        using var recordedSignal = new SemaphoreSlim(0);
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var server = await ProgressMcpServer.StartAsync();
        server.Work = async call =>
        {
            // One report at a time, each after the record holds the one before it: nothing is coalesced, so the
            // record holds exactly this many and what the front end misses can only have been dropped for it.
            for (var step = 1; step <= Reports; step++)
            {
                await call.ReportAsync(step, Reports, message);

                if (!await recordedSignal.WaitAsync(WaitUntil.DefaultTimeout, cancellationToken))
                {
                    throw new InvalidOperationException($"Report {step} was never recorded.");
                }
            }

            await release.Task;

            return "done";
        };
        await using var host = await StartMcpAsync(
            server,
            static options =>
            {
                options.ToolProgress.MaxEventsPerCall = Reports;
                options.ToolProgress.MinInterval = TimeSpan.Zero;
            },
            services => services.AddSingleton<IRunEventSink>(new ProgressSink(recordedSignal)));

        using var request = RunRequest(AGUIInputs.User("t-slow", "go"));
        using var response = await host.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);

        // Nothing is read while the call reports.
        var store = host.Services.GetRequiredService<IRunStore>();
        Guid runId = default;
        await WaitUntil.TrueAsync(
            async () =>
            {
                var runs = await store.QueryRunsAsync(new RunQuery(), TestContext.Current.CancellationToken);
                runId = runs.SingleOrDefault()?.Id ?? default;

                return runId != default && await ProgressValuesAsync(store, runId) is [.., Reports];
            },
            "the last report to be recorded");
        var recorded = await ProgressValuesAsync(store, runId);
        release.SetResult();

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var sent = body.Split('\n')
            .Where(static line => line.StartsWith("data: ", StringComparison.Ordinal))
            .Select(static line => JsonDocument.Parse(line["data: ".Length..]).RootElement)
            .Where(static e => Named(e, "tracon.tool.progress"))
            .Select(static e => e.GetProperty("value").GetProperty("payload").GetProperty("progress").GetDouble())
            .ToList();

        recorded.Count.ShouldBe(Reports);
        sent.Count.ShouldBeLessThan(Reports, "the waiting signals are bounded");
        sent.Count.ShouldBeGreaterThan(0);
        sent[^1].ShouldBe(Reports, "the newest report is kept");
        body.ShouldContain("RUN_FINISHED", Case.Sensitive);
    }

    private static async Task<List<double>> ProgressValuesAsync(IRunStore store, Guid runId)
    {
        var values = new List<double>();

        await foreach (var runEvent in store.ReadEventsAsync(runId, cancellationToken: TestContext.Current.CancellationToken))
        {
            if (string.Equals(runEvent.CustomType, RunEventCustomTypes.ToolProgress, StringComparison.Ordinal))
            {
                using var payload = JsonDocument.Parse(runEvent.Payload!);
                values.Add(payload.RootElement.GetProperty("progress").GetDouble());
            }
        }

        return values;
    }

    private static HttpRequestMessage RunRequest(RunAgentInput input)
        => new(HttpMethod.Post, new Uri($"{AGUITestHost.Pattern}/{Agent}", UriKind.Relative))
        {
            Content = new StringContent(
                JsonSerializer.Serialize(input, AGUIJsonSerializerContext.Default.RunAgentInput),
                Encoding.UTF8,
                new MediaTypeHeaderValue("application/json")),
        };

    private static bool Named(JsonElement e, string name)
        => string.Equals(e.GetProperty("type").GetString(), "CUSTOM", StringComparison.Ordinal)
            && string.Equals(e.GetProperty("name").GetString(), name, StringComparison.Ordinal);

    private static List<CustomEvent> Custom(AGUIResponse response, string name)
        => [.. response.Events.OfType<CustomEvent>().Where(e => string.Equals(e.Name, name, StringComparison.Ordinal))];

    private static TextContent Cited(string text) => new(text)
    {
        Annotations =
        [
            new CitationAnnotation
            {
                Title = "Release notes",
                Url = new Uri("https://docs.example.com/releases?sig=SECRET"),
                ToolName = "web_search",
            },
        ],
    };

    private static Task<AGUITestHost> StartScriptedAsync(IReadOnlyList<AIContent> contents, Action<IServiceCollection>? services = null)
        => AGUITestHost.StartAsync(
            builder => builder
                .AddModelProvider(new ContentModelProvider(contents))
                .AddAgent(new AgentDefinition
                {
                    Name = Agent,
                    Instructions = "Answer.",
                    Model = new ModelBinding { Provider = "scripted", Model = "scripted-1" },
                }),
            configureServices: services);

    private static async Task<AGUITestHost> StartMcpAsync(
        ProgressMcpServer server,
        Action<TraconMcpOptions>? options = null,
        Action<IServiceCollection>? services = null)
    {
        var host = await AGUITestHost.StartAsync(
            builder =>
            {
                builder.UseMcp(mcp => options?.Invoke(mcp));
                builder.AddModelProvider(new FakeModelProvider("progress-model").CallsTool("progress_work").EchoesLastToolResult());
            },
            configureServices: collection =>
            {
                collection.Configure<TraconEgressOptions>(static egress => egress.AllowPrivateNetworkTargets = true);
                services?.Invoke(collection);
            });

        try
        {
            using var keyResponse = await host.Client.PostAsJsonAsync(
                new Uri("/tracon/api/api-keys", UriKind.Relative),
                new { name = "agui-progress", scopes = new[] { "AgentsAdmin", "AgentsRead", "SecurityAdmin" } });
            keyResponse.EnsureSuccessStatusCode();
            var key = (await keyResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("plaintextKey").GetString()!;

            using var save = new HttpRequestMessage(HttpMethod.Put, new Uri("/tracon/api/mcp-servers/progress", UriKind.Relative))
            {
                Content = JsonContent.Create(new { endpoint = server.Endpoint.ToString(), requiresApproval = false }),
            };
            save.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var saved = await host.Client.SendAsync(save);
            saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());

            using var refreshed = await host.Client.PostAsync(new Uri("/tracon/api/mcp-servers/refresh", UriKind.Relative), content: null);
            refreshed.StatusCode.ShouldBe(HttpStatusCode.OK, await refreshed.Content.ReadAsStringAsync());

            using var agent = await host.Client.PostAsJsonAsync(
                new Uri("/tracon/api/agents", UriKind.Relative),
                new AgentDefinitionRequest
                {
                    Name = Agent,
                    Instructions = "Work.",
                    Model = new ModelBinding { Provider = "progress-model", Model = "progress" },
                    ToolNames = ["progress_work"],
                });
            agent.StatusCode.ShouldBe(HttpStatusCode.Created, await agent.Content.ReadAsStringAsync());

            return host;
        }
        catch
        {
            await host.DisposeAsync();

            throw;
        }
    }
    private sealed class ProgressSink(SemaphoreSlim recorded) : IRunEventSink
    {
        public ValueTask OnEventAsync(RunEvent runEvent, CancellationToken cancellationToken = default)
        {
            if (string.Equals(runEvent.CustomType, RunEventCustomTypes.ToolProgress, StringComparison.Ordinal))
            {
                recorded.Release();
            }

            return ValueTask.CompletedTask;
        }
    }
}
