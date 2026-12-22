using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Tests.Common;
using Tracon.Tests.Shared;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// An MCP server reports the progress of a tool call that is still running: the run records it, bounded, and its
/// stream sends it while the call runs.
/// </summary>
/// <remarks>
/// Everything runs against a real MCP server and the SDK's own client: the progress token, the notifications on the
/// call's response stream, their dispatch on the connection's receive loop and the write into the run meet only at
/// run time.
/// </remarks>
public sealed class McpToolProgressTests
{
    private const string Server = "progress";
    private const string Tool = Server + "_" + ProgressMcpServer.Tool;
    private const string Agent = "progress-agent";

    [Fact]
    public async Task A_call_records_a_bounded_progress_and_sends_it_while_the_tool_runs()
    {
        var release = Gate();
        var first = Gate();
        await using var server = await ProgressMcpServer.StartAsync();
        server.Work = async call =>
        {
            await call.ReportAsync(1, 500, "step 1");
            await first.Task;

            for (var step = 2; step <= 500; step++)
            {
                await call.ReportAsync(step, 500, $"step {step}");
            }

            await release.Task;

            return "done";
        };
        await using var host = await StartAsync(server, static options =>
        {
            options.ToolProgress.MaxEventsPerCall = 3;
            options.ToolProgress.MinInterval = TimeSpan.Zero;
        });
        await using var stream = await RunStream.OpenAsync(host, Agent);

        // The tool is held, so these frames are sent while it runs.
        await stream.ReadUntilAsync(IsProgress);
        first.SetResult();
        var live = await stream.ReadUntilAsync(() => stream.Progress.Count == 3 || stream.LastProgressValue >= 500);
        release.SetResult();
        await stream.ReadToEndAsync();

        server.Tokens.ShouldHaveSingleItem().ShouldNotBeNull("Tracon asked for progress");

        var progress = stream.Progress;
        progress.Count.ShouldBeInRange(2, 3);
        Values(progress).ShouldBe(Values(progress).Order().ToList(), "progress only increases");
        Values(progress)[0].ShouldBe(1);

        var (toolName, callId, text, payload) = Read(progress[0]);
        toolName.ShouldBe(Tool);
        callId.ShouldNotBeNullOrEmpty();
        text.ShouldBe("progress: 1/500");
        payload.ShouldNotBeNull();
        payload.Value.GetProperty("type").GetString().ShouldBe("tool_progress");
        payload.Value.GetProperty("total").GetDouble().ShouldBe(500);
        payload.Value.GetProperty("message").GetString().ShouldBe("step 1");

        // Byte for byte the recorded events, under the same call, and nothing past the cap.
        var run = await OutputTruncationTests.SingleRunAsync(host);
        var recorded = ProgressFrames(await OutputTruncationStreamingTests.EventFramesAsync(host, run.Id));
        recorded.Select(static frame => frame.Data).ShouldBe(progress.Select(static frame => frame.Data));
        live.IndexOf(progress[0]).ShouldBeGreaterThan(0, "the run frame comes first");
    }

    [Fact]
    public async Task With_progress_off_the_call_sends_no_progress_token()
    {
        await using var server = await ProgressMcpServer.StartAsync();
        server.Work = async call =>
        {
            await call.ReportAsync(1);

            return "done";
        };
        await using var host = await StartAsync(server, static options => options.ToolProgress.Enabled = false);
        await using var stream = await RunStream.OpenAsync(host, Agent);

        await stream.ReadToEndAsync();

        // The wire: a tools/call without _meta.progressToken, so the server has nothing to report to.
        server.Tokens.ShouldBe([null]);
        stream.Progress.ShouldBeEmpty();
    }

    [Fact]
    public async Task With_payloads_off_the_numbers_stay_and_the_message_does_not()
    {
        var release = Gate();
        await using var server = await ProgressMcpServer.StartAsync();
        server.Work = async call =>
        {
            await call.ReportAsync(3, 10, "secret-progress-message");
            await release.Task;

            return "done";
        };
        await using var host = await StartAsync(
            server,
            services: static services => services.Configure<TraconOptions>(static options => options.RunRecording.RecordToolPayloads = false));
        await using var stream = await RunStream.OpenAsync(host, Agent);

        await stream.ReadUntilAsync(IsProgress);
        release.SetResult();
        await stream.ReadToEndAsync();

        var (_, _, _, payload) = Read(stream.Progress.ShouldHaveSingleItem());
        payload.ShouldNotBeNull();
        payload.Value.GetProperty("progress").GetDouble().ShouldBe(3);
        payload.Value.GetProperty("total").GetDouble().ShouldBe(10);
        payload.Value.TryGetProperty("message", out _).ShouldBeFalse();
        stream.Frames.ShouldAllBe(static frame => !frame.Data.Contains("secret-progress-message", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Two_runs_of_the_shared_tool_get_their_own_progress()
    {
        var release = Gate();
        await using var server = await ProgressMcpServer.StartAsync();
        server.Work = async call =>
        {
            await call.ReportAsync(1, message: call.Who);
            await release.Task;

            return "done";
        };
        await using var host = await StartAsync(server, agents: [("agent-a", "a"), ("agent-b", "b")]);
        await using var a = await RunStream.OpenAsync(host, "agent-a");
        await using var b = await RunStream.OpenAsync(host, "agent-b");

        await a.ReadUntilAsync(IsProgress);
        await b.ReadUntilAsync(IsProgress);
        release.SetResult();
        await a.ReadToEndAsync();
        await b.ReadToEndAsync();

        foreach (var (stream, who) in new[] { (a, "a"), (b, "b") })
        {
            var frame = stream.Progress.ShouldHaveSingleItem();
            var (_, _, _, payload) = Read(frame);
            payload!.Value.GetProperty("message").GetString().ShouldBe(who);
            RunIdOf(frame).ShouldBe(stream.RunId);
        }
    }

    [Fact]
    public async Task A_progress_event_the_store_refuses_does_not_fail_the_tool()
    {
        var attempted = Gate();
        var release = Gate();
        await using var server = await ProgressMcpServer.StartAsync();
        server.Work = async call =>
        {
            await call.ReportAsync(1);
            await release.Task;

            return "done-after-refusal";
        };
        await using var host = await StartAsync(
            server,
            configureTracon: builder => builder.Services.ThrowFrom<IRunStore>(
                nameof(IRunStore.AppendEventAsync),
                static () => new InvalidOperationException("the event table is down"),
                when: arguments =>
                {
                    if (arguments[0] is not RunEvent { CustomType: RunEventCustomTypes.ToolProgress })
                    {
                        return false;
                    }

                    attempted.TrySetResult();

                    return true;
                }));
        await using var stream = await RunStream.OpenAsync(host, Agent);

        await attempted.Task.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);
        release.SetResult();
        await stream.ReadToEndAsync();

        stream.Frames.ShouldNotContain(static frame => string.Equals(frame.Event, "error", StringComparison.Ordinal));
        stream.Text.ShouldContain("done-after-refusal", Case.Sensitive);
    }

    [Fact]
    public async Task A_caller_that_leaves_during_a_reporting_call_cancels_the_run()
    {
        var release = Gate();
        await using var server = await ProgressMcpServer.StartAsync();
        server.Work = async call =>
        {
            await call.ReportAsync(1);
            await release.Task;

            return "done";
        };
        await using var host = await StartAsync(server);
        var runId = Guid.Empty;

        await using (var stream = await RunStream.OpenAsync(host, Agent))
        {
            await stream.ReadUntilAsync(IsProgress);
            runId = stream.RunId;
        }

        // Neither the listener nor the live hook holds the run open.
        var store = host.Services.GetRequiredService<IRunStore>();
        await WaitUntil.TrueAsync(
            async () => (await store.GetRunAsync(runId, TestContext.Current.CancellationToken))?.Status == RunStatus.Canceled,
            "the run to end as canceled");
        release.SetResult();
    }

    [Fact]
    public async Task A_call_suspended_for_input_leaves_no_listener_behind_and_the_answered_call_reports_again()
    {
        var release = Gate();
        await using var server = await ProgressMcpServer.StartAsync();
        server.Work = async call =>
        {
            await call.ReportAsync(1, message: "before asking");

            if (call.Request.InputResponses is null)
            {
                throw new InputRequiredException(
                    new Dictionary<string, InputRequest>(StringComparer.Ordinal)
                    {
                        ["name"] = InputRequest.ForElicitation(new ElicitRequestParams
                        {
                            Message = "Name?",
                            RequestedSchema = new ElicitRequestParams.RequestSchema
                            {
                                Properties = { ["name"] = new ElicitRequestParams.StringSchema { Title = "name" } },
                            },
                        }),
                    },
                    requestState: "state");
            }

            await call.ReportAsync(2, message: "after answer");
            await release.Task;

            return "greeted";
        };
        await using var host = await StartAsync(server);

        await using var first = await RunStream.OpenAsync(host, Agent, new AgentRunRequest { Message = "go", SessionId = "progress-ask" });
        await first.ReadToEndAsync();

        var inputs = first.Frames.Single(static frame => string.Equals(frame.Event, "inputs", StringComparison.Ordinal));
        var requestId = JsonDocument.Parse(inputs.Data).RootElement[0].GetProperty("requestId").GetString()!;
        var events = await OutputTruncationTests.EventsAsync(host, first.RunId);
        var suspended = events.Single(static e => e.Type == RunEventType.RunAwaitingInput);
        events.ShouldAllBe(e => !string.Equals(e.CustomType, RunEventCustomTypes.ToolProgress, StringComparison.Ordinal) || e.Sequence < suspended.Sequence);

        await using var second = await RunStream.OpenAsync(
            host,
            Agent,
            new AgentRunRequest
            {
                SessionId = "progress-ask",
                InputResponses =
                [
                    new ToolInputResponse
                    {
                        RequestId = requestId,
                        Action = ToolInputAction.Accept,
                        Content = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                        {
                            ["name"] = JsonSerializer.SerializeToElement("Ada"),
                        },
                    },
                ],
            });

        await second.ReadUntilAsync(() => second.LastProgressValue >= 2);
        release.SetResult();
        await second.ReadToEndAsync();

        second.Text.ShouldContain("greeted", Case.Sensitive);
    }

    [Fact]
    public async Task A_tool_that_runs_as_a_task_completes_and_records_no_progress()
    {
        var tasks = new InMemoryMcpTaskStore { DefaultPollIntervalMs = 100 };
        await using var server = await ProgressMcpServer.StartAsync(builder => builder.WithTasks(
            tasks,
            static options => options.ExecutionModeSelector = static _ => McpTaskExecutionMode.Optional));
        server.Work = static async call =>
        {
            await call.ReportAsync(1);

            return "task-done";
        };
        await using var host = await StartAsync(server, static options => options.EnableTasks = true);
        await using var stream = await RunStream.OpenAsync(host, Agent);

        await stream.ReadToEndAsync();

        stream.Text.ShouldContain("task-done", Case.Sensitive);

        // The Tasks extension does not support progress notifications for tasks: the documented limit.
        stream.Progress.ShouldBeEmpty();
        (await OutputTruncationTests.EventsAsync(host, stream.RunId))
            .ShouldNotContain(static e => string.Equals(e.CustomType, RunEventCustomTypes.ToolProgress, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_server_with_tasks_that_answers_directly_is_heard()
    {
        var release = Gate();
        var tasks = new InMemoryMcpTaskStore { DefaultPollIntervalMs = 100 };
        await using var server = await ProgressMcpServer.StartAsync(builder => builder.WithTasks(
            tasks,
            static options => options.ExecutionModeSelector = static _ => McpTaskExecutionMode.Synchronous));
        server.Work = async call =>
        {
            await call.ReportAsync(1, message: "direct");
            await release.Task;

            return "done";
        };
        await using var host = await StartAsync(server, static options => options.EnableTasks = true);
        await using var stream = await RunStream.OpenAsync(host, Agent);

        await stream.ReadUntilAsync(IsProgress);
        release.SetResult();
        await stream.ReadToEndAsync();

        server.Tokens.ShouldHaveSingleItem().ShouldNotBeNull();
        var (_, _, _, payload) = Read(stream.Progress.ShouldHaveSingleItem());
        payload!.Value.GetProperty("message").GetString().ShouldBe("direct");
    }

    private static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static bool IsProgress(SseFrame frame)
        => string.Equals(frame.Event, "custom", StringComparison.Ordinal)
            && frame.Data.Contains(RunEventCustomTypes.ToolProgress, StringComparison.Ordinal);

    private static List<SseFrame> ProgressFrames(IEnumerable<SseFrame> frames) => [.. frames.Where(IsProgress)];

    private static List<double> Values(IEnumerable<SseFrame> frames)
        => [.. frames.Select(static frame => Read(frame).Payload!.Value.GetProperty("progress").GetDouble())];

    private static (string? ToolName, string? CallId, string? Text, JsonElement? Payload) Read(SseFrame frame)
    {
        using var data = JsonDocument.Parse(frame.Data);
        var root = data.RootElement;
        JsonElement? payload = null;

        if (root.TryGetProperty("payload", out var raw) && raw.ValueKind == JsonValueKind.String)
        {
            using var parsed = JsonDocument.Parse(raw.GetString()!);
            payload = parsed.RootElement.Clone();
        }

        return (
            root.GetProperty("toolName").GetString(),
            root.GetProperty("toolCallId").GetString(),
            root.GetProperty("text").GetString(),
            payload);
    }

    private static Guid RunIdOf(SseFrame frame)
    {
        using var data = JsonDocument.Parse(frame.Data);

        return data.RootElement.GetProperty("runId").GetGuid();
    }

    private static async Task<TraconTestHost> StartAsync(
        ProgressMcpServer server,
        Action<TraconMcpOptions>? options = null,
        Action<IServiceCollection>? services = null,
        Action<ITraconBuilder>? configureTracon = null,
        IReadOnlyList<(string Name, string? Who)>? agents = null)
    {
        agents ??= [(Agent, null)];

        var host = await TraconTestHost.StartAsync(
            builder =>
            {
                builder.UseMcp(mcp => options?.Invoke(mcp));
                configureTracon?.Invoke(builder);

                foreach (var (name, who) in agents)
                {
                    builder.AddModelProvider(new FakeModelProvider(name + "-model")
                        .CallsTool(Tool, who is null ? null : new { who })
                        .EchoesLastToolResult());
                }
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
                new { name = "progress", scopes = new[] { "AgentsAdmin", "AgentsRead", "SecurityAdmin" } });
            keyResponse.EnsureSuccessStatusCode();
            var key = (await keyResponse.Content.ReadFromJsonAsync<ApiKeyCreationResult>()).ShouldNotBeNull().PlaintextKey;

            using var save = new HttpRequestMessage(HttpMethod.Put, new Uri($"/tracon/api/mcp-servers/{Server}", UriKind.Relative))
            {
                Content = JsonContent.Create(new { endpoint = server.Endpoint.ToString(), requiresApproval = false }),
            };
            save.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var saved = await host.Client.SendAsync(save);
            saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());

            using var refreshed = await host.Client.PostAsync(new Uri("/tracon/api/mcp-servers/refresh", UriKind.Relative), content: null);
            refreshed.StatusCode.ShouldBe(HttpStatusCode.OK, await refreshed.Content.ReadAsStringAsync());

            foreach (var (name, _) in agents)
            {
                using var agent = await host.Client.PostAsJsonAsync(
                    new Uri("/tracon/api/agents", UriKind.Relative),
                    new AgentDefinitionRequest
                    {
                        Name = name,
                        Instructions = "Work.",
                        Model = new ModelBinding { Provider = name + "-model", Model = "progress" },
                        ToolNames = [Tool],
                    });
                agent.StatusCode.ShouldBe(HttpStatusCode.Created, await agent.Content.ReadAsStringAsync());
            }

            return host;
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    /// <summary>A run's SSE stream, read one frame at a time, so a test can look at it while the tool is held.</summary>
    private sealed class RunStream : IAsyncDisposable
    {
        private readonly HttpResponseMessage _response;
        private readonly IAsyncEnumerator<SseFrame> _reader;
        private readonly CancellationTokenSource _leave;
        private readonly List<SseFrame> _frames = [];

        private RunStream(HttpResponseMessage response, IAsyncEnumerator<SseFrame> reader, CancellationTokenSource leave)
        {
            _response = response;
            _reader = reader;
            _leave = leave;
        }

        public IReadOnlyList<SseFrame> Frames => _frames;

        public List<SseFrame> Progress => ProgressFrames(_frames);

        public double LastProgressValue => Values(Progress) is { Count: > 0 } values ? values[^1] : 0;

        public Guid RunId
        {
            get
            {
                using var run = JsonDocument.Parse(_frames.First(static frame => string.Equals(frame.Event, "run", StringComparison.Ordinal)).Data);

                return run.RootElement.GetProperty("runId").GetGuid();
            }
        }

        public string Text => string.Concat(_frames
            .Where(static frame => string.Equals(frame.Event, "update", StringComparison.Ordinal))
            .Select(static frame => frame.Data));

        public static async Task<RunStream> OpenAsync(TraconTestHost host, string agent, AgentRunRequest? request = null)
        {
            var leave = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            using var message = new HttpRequestMessage(HttpMethod.Post, new Uri($"/tracon/api/agents/{agent}/run", UriKind.Relative))
            {
                Content = JsonContent.Create(request ?? new AgentRunRequest { Message = "go" }),
            };
            var response = await host.Client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, leave.Token);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            var reader = SseReader.ReadAsync(await response.Content.ReadAsStreamAsync(leave.Token), leave.Token).GetAsyncEnumerator(leave.Token);

            return new RunStream(response, reader, leave);
        }

        /// <summary>Reads until a frame satisfies <paramref name="stop"/>.</summary>
        public async Task<List<SseFrame>> ReadUntilAsync(Func<SseFrame, bool> stop)
        {
            while (!_frames.Exists(frame => stop(frame)))
            {
                (await NextAsync()).ShouldBeTrue($"the stream ended first: {string.Join(' ', _frames.Select(static f => f.Event))}");
            }

            return _frames;
        }

        /// <summary>Reads until <paramref name="condition"/> holds.</summary>
        public async Task<List<SseFrame>> ReadUntilAsync(Func<bool> condition)
        {
            while (!condition())
            {
                (await NextAsync()).ShouldBeTrue($"the stream ended first: {string.Join(' ', _frames.Select(static f => f.Event))}");
            }

            return _frames;
        }

        public async Task ReadToEndAsync()
        {
            while (await NextAsync())
            {
                // Read the rest.
            }
        }

        public async ValueTask DisposeAsync()
        {
            // A test that leaves before the end is a client that disconnects.
            await _leave.CancelAsync();

            try
            {
                await _reader.DisposeAsync();
            }
            catch (OperationCanceledException)
            {
                // The read in flight ends with the cancellation.
            }

            _response.Dispose();
            _leave.Dispose();
        }

        private async Task<bool> NextAsync()
        {
            var more = await _reader.MoveNextAsync().AsTask().WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);

            if (more)
            {
                _frames.Add(_reader.Current);
            }

            return more;
        }
    }
}
