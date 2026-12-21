using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Tracon.Mcp.UnitTests;

/// <summary>
/// A tool of a server that offers the MCP Tasks extension is called as a task when the installation turns tasks on:
/// the server hands back a task id and Tracon polls for the result.
/// </summary>
/// <remarks>
/// <para>
/// The server is scripted, so a test can make it say what an untrusted one might: a wait of zero or of a billion years,
/// a task with no id, a completed task with no result, an error of a megabyte, a poll that never parses. The catalog,
/// the connection, the MCP client and Tracon's tool chain are the real ones.
/// </para>
/// <para>
/// Every wait runs on a clock the test moves. The connection limit (one minute) is longer than the longest poll wait, so
/// moving the clock to the next poll never expires a request that is in flight.
/// </para>
/// </remarks>
public sealed class McpTaskToolTests
{
    private const string TasksCapabilities = """{"tools":{},"extensions":{"io.modelcontextprotocol/tasks":{}}}""";

    private const string Stamp = "\"createdAt\":\"2026-12-22T00:00:00Z\",\"lastUpdatedAt\":\"2026-12-22T00:00:00Z\"";

    private static readonly TimeSpan MinPoll = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxPoll = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ToolTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TaskTimeout = TimeSpan.FromMinutes(10);

    [Theory]
    [InlineData("""{"content":[{"type":"text","text":"done"}]}""")]
    [InlineData("""{"content":[{"type":"text","text":"a"},{"type":"text","text":"b"}]}""")]
    [InlineData("""{"content":[{"type":"text","text":"x"}],"structuredContent":{"answer":42}}""")]
    [InlineData("""{"content":[{"type":"text","text":"broke"}],"isError":true}""")]
    [InlineData("""{"content":[{"type":"image","data":"aGVsbG8=","mimeType":"image/png"}]}""")]
    [InlineData("""{"content":[{"type":"text","text":"x"}],"_meta":{"app.example/key":"v"}}""")]
    [InlineData("""{"content":[{"type":"text","text":"x"}],"_meta":{"io.modelcontextprotocol/serverInfo":{"name":"s","version":"1"}}}""")]
    [InlineData("""{"content":[]}""")]
    public async Task A_completed_task_gives_the_model_what_a_direct_call_gives(string result)
    {
        await using var direct = await Rig.StartAsync(new TaskScript { Direct = result }, enableTasks: false);
        var expected = Serialize(await direct.Tool.InvokeAsync(NoArguments(), TestContext.Current.CancellationToken));

        var script = new TaskScript { Direct = result, Poll = _ => Completed(result) };
        await using var rig = await Rig.StartAsync(script);

        var actual = Serialize(await rig.RunAsync(rig.Tool));

        actual.ShouldBe(expected);
        script.Polls.ShouldBe(1, "the result came from the task, not from the call");
    }

    [Theory]
    [InlineData("0", 1)]
    [InlineData("-5", 1)]
    [InlineData(null, 1)]
    [InlineData("500", 1)]
    [InlineData("5000", 5)]
    [InlineData("9223372036854775807", 20)]
    public async Task A_suggested_wait_is_kept_between_the_bounds(string? suggested, int expectedSeconds)
    {
        var expected = TimeSpan.FromSeconds(expectedSeconds);
        var script = new TaskScript { Created = Created("t-1", suggested), Poll = _ => Completed(TextResult("done")) };
        await using var rig = await Rig.StartAsync(script);

        var call = StartCall(rig.Tool);

        await WaitUntil.TrueAsync(() => rig.Clock.Pending.Contains(expected), "the wait before the first poll to be armed");
        rig.Clock.Advance(expected - TimeSpan.FromMilliseconds(1));
        script.Polls.ShouldBe(0, "no poll before the wait has passed");

        rig.Clock.Advance(TimeSpan.FromMilliseconds(1));

        TextOf(await call.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken)).ShouldContain("done");
        script.Polls.ShouldBe(1);
    }

    [Fact]
    public async Task A_wait_a_poll_suggests_replaces_the_one_of_the_creation()
    {
        var script = new TaskScript
        {
            Created = Created("t-1", "1000"),
            Poll = poll => poll == 1 ? Working(pollIntervalMs: "5000") : Completed(TextResult("done")),
        };
        await using var rig = await Rig.StartAsync(script);

        await rig.RunAsync(rig.Tool);

        rig.Clock.Steps.ShouldBe([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5)]);
    }

    [Fact]
    public async Task A_failed_task_is_a_tool_error_with_the_servers_message_cut_short()
    {
        var message = "quota " + new string('x', 100_000);
        var script = new TaskScript
        {
            Poll = _ => "{\"taskId\":\"t-1\",\"status\":\"failed\"," + Stamp + ",\"error\":{\"code\":-32000,\"message\":\"" + message + "\"}}",
        };
        await using var rig = await Rig.StartAsync(script);

        var failure = await Should.ThrowAsync<TraconException>(() => rig.RunAsync(rig.Inner));

        failure.Message.ShouldContain("'srv'", Case.Sensitive);
        failure.Message.ShouldContain("quota xxx", Case.Sensitive);
        failure.Message.Length.ShouldBeLessThan(3000, "the server's text is cut");
        script.Cancels.ShouldBe(0, "a task that has ended is not cancelled");
    }

    [Fact]
    public async Task A_task_the_server_cancelled_is_a_tool_error()
    {
        var script = new TaskScript { Poll = _ => "{\"taskId\":\"t-1\",\"status\":\"cancelled\"," + Stamp + "}" };
        await using var rig = await Rig.StartAsync(script);

        var failure = await Should.ThrowAsync<TraconException>(() => rig.RunAsync(rig.Inner));

        failure.Message.ShouldContain("cancelled", Case.Sensitive);
        script.Cancels.ShouldBe(0);
    }

    [Fact]
    public async Task A_completed_task_with_a_null_result_is_a_tool_error()
    {
        var script = new TaskScript { Poll = _ => Completed("null") };
        await using var rig = await Rig.StartAsync(script);

        var failure = await Should.ThrowAsync<TraconException>(() => rig.RunAsync(rig.Inner));

        failure.Message.ShouldContain("no result", Case.Sensitive);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("line one\\r\\nforged log line")]
    [InlineData("long")]
    public async Task A_task_without_a_usable_id_is_a_tool_error_and_nothing_is_polled(string taskId)
    {
        // The id is written back in a request header and to the log: an empty one, one with control characters and one
        // of two thousand characters are refused.
        var sent = string.Equals(taskId, "long", StringComparison.Ordinal) ? new string('t', 2000) : taskId;
        var script = new TaskScript { Created = Created(sent, "0") };
        await using var rig = await Rig.StartAsync(script);

        var failure = await Should.ThrowAsync<TraconException>(() => rig.RunAsync(rig.Inner));

        failure.Message.ShouldContain("task id", Case.Sensitive);
        script.Polls.ShouldBe(0);
        script.Cancels.ShouldBe(0);
    }

    [Fact]
    public async Task Three_failed_polls_in_a_row_end_the_call_and_cancel_the_task()
    {
        // A poll the client cannot read: no task id.
        var script = new TaskScript { Poll = _ => "{\"status\":\"working\"}" };
        await using var rig = await Rig.StartAsync(script);

        var failure = await Should.ThrowAsync<TraconException>(() => rig.RunAsync(rig.Inner));

        failure.Message.ShouldContain("tasks/get", Case.Sensitive);
        script.Polls.ShouldBe(3);
        await WaitUntil.TrueAsync(() => script.Cancels == 1, "the abandoned task to be cancelled");
    }

    [Fact]
    public async Task Failed_polls_that_are_not_in_a_row_do_not_end_the_call()
    {
        const string Broken = "{\"status\":\"working\"}";
        var script = new TaskScript
        {
            Poll = poll => poll switch
            {
                1 or 2 or 4 or 5 => Broken,
                3 => Working(pollIntervalMs: null),
                _ => Completed(TextResult("done")),
            },
        };
        await using var rig = await Rig.StartAsync(script);

        TextOf(await rig.RunAsync(rig.Tool)).ShouldContain("done");
        script.Polls.ShouldBe(6);
        script.Cancels.ShouldBe(0);
    }

    [Fact]
    public async Task A_poll_answer_over_the_response_limit_is_a_failed_poll()
    {
        // The polls go through the same client, so the response limit of the connection holds for them.
        var script = new TaskScript { Poll = _ => Completed(TextResult(new string('x', 200_000))) };
        await using var rig = await Rig.StartAsync(script, maxResponseBytes: 64 * 1024);

        await Should.ThrowAsync<TraconException>(() => rig.RunAsync(rig.Inner));

        script.Polls.ShouldBe(3);
    }

    [Fact]
    public async Task A_server_that_keeps_asking_for_input_is_cut_off_after_ten_rounds()
    {
        // Outside a run Tracon declines each request; a server that asks a new one on every poll must not keep the call
        // for the whole TaskTimeout.
        var script = new TaskScript { Poll = poll => InputRequired($"k-{poll}") };
        await using var rig = await Rig.StartAsync(script);

        var failure = await Should.ThrowAsync<TraconException>(() => rig.RunAsync(rig.Inner));

        failure.Message.ShouldContain("10", Case.Sensitive);
        script.Updates.ShouldBe(10);
        await WaitUntil.TrueAsync(() => script.Cancels == 1, "the abandoned task to be cancelled");
    }

    [Fact]
    public async Task A_request_already_answered_is_not_answered_again()
    {
        var script = new TaskScript
        {
            Poll = poll => poll < 3 ? InputRequired("k-1") : Completed(TextResult("done")),
        };
        await using var rig = await Rig.StartAsync(script);

        TextOf(await rig.RunAsync(rig.Tool)).ShouldContain("done");
        script.Updates.ShouldBe(1);
    }

    [Fact]
    public async Task A_caller_that_cancels_sends_tasks_cancel_and_does_not_wait_for_the_answer()
    {
        // The server never answers tasks/cancel: an untrusted server must not hold up the caller's own cancellation.
        var script = new TaskScript { Poll = _ => Working(pollIntervalMs: null), CancelAnswer = null };
        await using var rig = await Rig.StartAsync(script);
        using var caller = new CancellationTokenSource();

        var call = StartCall(rig.Tool, caller.Token);
        await WaitUntil.TrueAsync(() => rig.Clock.Pending.Contains(MinPoll), "the wait before the first poll to be armed");

        await caller.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => call.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken));
        await WaitUntil.TrueAsync(() => script.Cancels == 1, "tasks/cancel to reach the server");

        // Closing the connection waits for that cancel, but no longer than the connection limit.
        var closing = rig.Catalog.DisposeAsync().AsTask();
        await WaitUntil.TrueAsync(() => rig.Clock.Pending.Contains(ConnectionTimeout), "the cancel limit to be armed");
        closing.IsCompleted.ShouldBeFalse("the connection waits for the cancel it sent");

        rig.Clock.Advance(ConnectionTimeout);

        await closing.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_creation_request_the_server_never_answers_ends_at_the_tool_timeout()
    {
        // A server that does not open a task is cut where it was cut before tasks: at DefaultTimeout.
        var script = new TaskScript { Created = null };
        await using var rig = await Rig.StartAsync(script);

        var call = StartCall(rig.Inner);
        await WaitUntil.TrueAsync(() => rig.Clock.Pending.Contains(ToolTimeout), "the creation limit to be armed");
        rig.Clock.Advance(ToolTimeout);

        var failure = await Should.ThrowAsync<TraconToolTimeoutException>(
            () => call.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken));
        failure.Timeout.ShouldBe(ToolTimeout);
        failure.ToolName.ShouldBe("srv_echo");
    }

    [Fact]
    public async Task A_server_that_offers_the_extension_gives_its_tools_the_task_timeout()
    {
        await using var rig = await Rig.StartAsync(new TaskScript());

        rig.Descriptor.Timeout.ShouldBe(TaskTimeout);
    }

    [Theory]
    [InlineData(false, TasksCapabilities)]
    [InlineData(true, """{"tools":{}}""")]
    public async Task Without_tasks_the_call_declares_no_task_capability_and_keeps_the_tool_timeout(bool enableTasks, string capabilities)
    {
        var script = new TaskScript { Direct = TextResult("direct") };
        await using var rig = await Rig.StartAsync(script, enableTasks: enableTasks, capabilities: capabilities);

        TextOf(await rig.Tool.InvokeAsync(NoArguments(), TestContext.Current.CancellationToken)).ShouldContain("direct");

        rig.Descriptor.Timeout.ShouldBeNull("the tool keeps the installation's DefaultTimeout");
        var sent = script.Calls.ShouldHaveSingleItem();
        sent.ToJsonString().ShouldNotContain("io.modelcontextprotocol/tasks");
        sent["_meta"]?["io.modelcontextprotocol/clientCapabilities"]?["extensions"].ShouldBeNull();
        script.Polls.ShouldBe(0);
    }

    private static AIFunctionArguments NoArguments() => new(StringComparer.Ordinal);

    private static string TextOf(object? result) => result?.ToString() ?? string.Empty;

    /// <summary>Starts a call without moving the clock.</summary>
    private static Task<object?> StartCall(AIFunction function, CancellationToken? cancellationToken = null)
    {
        var token = cancellationToken ?? TestContext.Current.CancellationToken;

        return Task.Run(async () => await function.InvokeAsync(NoArguments(), token), CancellationToken.None);
    }

    private static string Serialize(object? value)
        => JsonSerializer.Serialize(value, AIJsonUtilities.DefaultOptions);

    private static string TextResult(string text) => "{\"content\":[{\"type\":\"text\",\"text\":\"" + text + "\"}]}";

    private static string Created(string taskId, string? pollIntervalMs)
        => "{\"resultType\":\"task\",\"taskId\":\"" + taskId + "\",\"status\":\"working\"," + Stamp
            + (pollIntervalMs is null ? string.Empty : ",\"pollIntervalMs\":" + pollIntervalMs) + "}";

    private static string Working(string? pollIntervalMs)
        => "{\"taskId\":\"t-1\",\"status\":\"working\"," + Stamp
            + (pollIntervalMs is null ? string.Empty : ",\"pollIntervalMs\":" + pollIntervalMs) + "}";

    private static string Completed(string result)
        => "{\"taskId\":\"t-1\",\"status\":\"completed\"," + Stamp + ",\"result\":" + result + "}";

    private static string InputRequired(string key)
        => "{\"taskId\":\"t-1\",\"status\":\"input_required\"," + Stamp + ",\"inputRequests\":{\"" + key + "\":{\"method\":\"elicitation/create\","
            + "\"params\":{\"mode\":\"form\",\"message\":\"Name?\",\"requestedSchema\":{\"type\":\"object\",\"properties\":{}}}}}}";

    /// <summary>What the scripted server answers, and what it was asked.</summary>
    private sealed class TaskScript
    {
        private int _polls;
        private int _cancels;
        private int _updates;

        /// <summary>The answer to a call that does not declare the task capability.</summary>
        public string Direct { get; init; } = TextResult("direct");

        /// <summary>The answer to a call that does; <see langword="null"/> never answers.</summary>
        public string? Created { get; init; } = McpTaskToolTests.Created("t-1", "0");

        /// <summary>The answer to each <c>tasks/get</c>, by its number from 1.</summary>
        public Func<int, string> Poll { get; init; } = _ => Completed(TextResult("done"));

        /// <summary>The answer to <c>tasks/cancel</c>; <see langword="null"/> never answers.</summary>
        public string? CancelAnswer { get; init; } = "{\"resultType\":\"complete\"}";

        public int Polls => Volatile.Read(ref _polls);

        public int Cancels => Volatile.Read(ref _cancels);

        public int Updates => Volatile.Read(ref _updates);

        /// <summary>The parameters of every <c>tools/call</c>.</summary>
        public List<JsonNode> Calls { get; } = [];

        public Task<string?> AnswerAsync(string method, JsonNode? parameters)
        {
            switch (method)
            {
                case "tools/list":
                    return Task.FromResult<string?>("""{"tools":[{"name":"echo","inputSchema":{"type":"object","properties":{}}}]}""");

                case "tools/call":
                    lock (Calls)
                    {
                        Calls.Add(parameters!.DeepClone());
                    }

                    var asTask = parameters?["_meta"]?["io.modelcontextprotocol/clientCapabilities"]?["extensions"]?["io.modelcontextprotocol/tasks"] is not null;

                    return Task.FromResult(asTask ? Created : Direct);

                case "tasks/get":
                    return Task.FromResult<string?>(Poll(Interlocked.Increment(ref _polls)));

                case "tasks/cancel":
                    Interlocked.Increment(ref _cancels);

                    return Task.FromResult(CancelAnswer);

                case "tasks/update":
                    Interlocked.Increment(ref _updates);

                    return Task.FromResult<string?>("{\"resultType\":\"complete\"}");

                default:
                    return Task.FromResult<string?>("{}");
            }
        }
    }

    /// <summary>A catalog connected to the scripted server, on a clock the test moves.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        private readonly ScriptedMcpServer _server;

        private Rig(ScriptedMcpServer server, McpToolCatalog catalog, ManualClock clock)
        {
            _server = server;
            Catalog = catalog;
            Clock = clock;

            var tools = catalog.ForTenant("default");
            tools.TryGet("srv_echo", out var declaration).ShouldBeTrue("the scripted server's tool is listed");
            Tool = (AIFunction)declaration;
            Descriptor = tools.Descriptors.ShouldHaveSingleItem();
        }

        public McpToolCatalog Catalog { get; }

        public ManualClock Clock { get; }

        /// <summary>The tool as the model calls it, through Tracon's whole chain.</summary>
        public AIFunction Tool { get; }

        /// <summary>The MCP part of the chain, whose errors are still exceptions.</summary>
        public AIFunction Inner => Tool.GetService<McpElicitingTool>().ShouldNotBeNull();

        public ToolDescriptor Descriptor { get; }

        public static async Task<Rig> StartAsync(
            TaskScript script,
            bool enableTasks = true,
            string capabilities = TasksCapabilities,
            int? maxResponseBytes = null)
        {
            var server = ScriptedMcpServer.Start((method, parameters, _, _) => script.AnswerAsync(method, parameters), capabilities);
            var servers = new InMemoryMcpServerStore();

            await servers.SaveAsync(
                new McpServerDefinition
                {
                    Id = Guid.NewGuid(),
                    TenantId = "default",
                    Name = "srv",
                    Endpoint = server.Endpoint,
                    RequiresApproval = false,
                },
                TestContext.Current.CancellationToken);

            var options = new TraconMcpOptions
            {
                ConnectionTimeout = ConnectionTimeout,
                EnableTasks = enableTasks,
                TaskTimeout = TaskTimeout,
                TaskMinPollInterval = MinPoll,
                TaskMaxPollInterval = MaxPoll,
            };

            if (maxResponseBytes is { } limit)
            {
                options.MaxResponseBytes = limit;
            }

            var clock = new ManualClock();
            var catalog = new McpToolCatalog(
                servers,
                new InMemoryTenantStore(),
                new EmptyMcpConfiguration(),
                Options.Create(new TraconOptions { Tools = new TraconToolOptions { DefaultTimeout = ToolTimeout } }),
                Options.Create(options),
                NullLoggerFactory.Instance,
                new McpOAuthTokenCacheRegistry(),
                new AllowAllToolAuthorizationHandler(),
                McpToolPolicyTestGates.Open(),
                McpToolPolicyTestGates.NoApprovalPolicies(),
                NoOpToolArgumentsValidator.Instance,
                attribution: null,
                egressGuard: new EgressSocketGuard(static () => new EgressAddressPolicy(AllowPrivateNetworkTargets: true, AllowLoopback: true)),
                timeProvider: clock);

            await catalog.RefreshAsync(TestContext.Current.CancellationToken);

            return new Rig(server, catalog, clock);
        }

        /// <summary>Runs a call to its end, moving the clock to each poll.</summary>
        public async Task<object?> RunAsync(AIFunction function)
        {
            var call = StartCall(function);

            await Clock.AdvanceUntilAsync(call, within: MaxPoll);

            return await call;
        }

        public async ValueTask DisposeAsync()
        {
            await Catalog.DisposeAsync();
            await _server.DisposeAsync();
        }
    }
}
