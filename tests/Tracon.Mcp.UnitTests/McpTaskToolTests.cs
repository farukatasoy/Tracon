using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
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

    /// <summary>
    /// The MCP client repeats a request whose result is <c>input_required</c> at once, up to ten times. For the state of a task that
    /// was eleven requests for each poll and thirty-three before the call failed, whatever the poll interval said.
    /// </summary>
    [Fact]
    public async Task A_server_that_answers_a_poll_with_a_request_for_input_is_asked_once_and_the_call_fails()
    {
        var script = new TaskScript { Poll = _ => "{\"resultType\":\"input_required\",\"requestState\":\"s-1\"}" };
        await using var rig = await Rig.StartAsync(script);

        var failure = await Should.ThrowAsync<TraconException>(() => rig.RunAsync(rig.Inner));

        failure.Message.ShouldContain("instead of the state of the task", Case.Sensitive);
        script.Polls.ShouldBe(1);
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

        // The cancel the silent server never answers ends at its limit, so the test can close the connection.
        rig.Clock.Advance(ConnectionTimeout);
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("disabled")]
    [InlineData("deleted")]
    [InlineData("host stops")]
    public async Task A_closing_connection_cancels_the_task_it_follows(string why)
    {
        var script = new TaskScript { Poll = _ => Working(pollIntervalMs: null) };
        await using var rig = await Rig.StartAsync(script);

        var call = StartCall(rig.Tool);
        await WaitUntil.TrueAsync(() => rig.Clock.Pending.Contains(MinPoll), "the wait before the first poll to be armed");

        await rig.CloseAsync(why);

        // A refresh returns before the close it starts has ended.
        await WaitUntil.TrueAsync(() => script.Cancels == 1, "the server to be told to cancel");
        TextOf(await call.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken))
            .ShouldContain("was closed while Tracon waited", Case.Sensitive);
    }

    [Fact]
    public async Task Closing_waits_for_the_cancel_it_sends()
    {
        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var script = new TaskScript { Poll = _ => Working(pollIntervalMs: null), HeldCancel = answer.Task };
        await using var rig = await Rig.StartAsync(script);

        var call = StartCall(rig.Tool);
        await WaitUntil.TrueAsync(() => rig.Clock.Pending.Contains(MinPoll), "the wait before the first poll to be armed");

        var closing = rig.Catalog.DisposeAsync().AsTask();

        // The server holds the cancel: from here on the connection can only finish by waiting for it.
        await WaitUntil.TrueAsync(() => script.Cancels == 1, "tasks/cancel to reach the server");
        closing.IsCompleted.ShouldBeFalse("the connection waits for the cancel it sent");

        answer.SetResult("{\"resultType\":\"complete\"}");

        await closing.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);
        await call.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_server_that_never_answers_the_cancel_holds_closing_no_longer_than_the_connection_limit()
    {
        var script = new TaskScript { Poll = _ => Working(pollIntervalMs: null), CancelAnswer = null };
        await using var rig = await Rig.StartAsync(script);

        var call = StartCall(rig.Tool);
        await WaitUntil.TrueAsync(() => rig.Clock.Pending.Contains(MinPoll), "the wait before the first poll to be armed");

        var closing = rig.Catalog.DisposeAsync().AsTask();
        await WaitUntil.TrueAsync(
            () => script.Cancels == 1 && rig.Clock.Pending.Contains(ConnectionTimeout), "the cancel and its limit");
        closing.IsCompleted.ShouldBeFalse();

        rig.Clock.Advance(ConnectionTimeout);

        await closing.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);
        await call.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_caller_that_cancels_while_the_task_is_being_opened_cancels_it_once_the_server_answers()
    {
        var opening = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var script = new TaskScript { HeldCreation = opening.Task };
        await using var rig = await Rig.StartAsync(script);
        using var caller = new CancellationTokenSource();

        var call = StartCall(rig.Inner, caller.Token);
        await WaitUntil.TrueAsync(() => script.CallCount == 1, "the request to reach the server");

        await caller.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => call.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken));
        script.Cancels.ShouldBe(0, "no task is known yet");

        opening.SetResult(Created("t-1", "0"));

        await WaitUntil.TrueAsync(() => script.Cancels == 1, "the task the server opened to be cancelled");
        script.Polls.ShouldBe(0);
    }

    [Fact]
    public async Task A_request_the_server_answers_after_the_grace_is_cancelled_as_a_request()
    {
        var script = new TaskScript { Created = null };
        await using var rig = await Rig.StartAsync(script);
        using var caller = new CancellationTokenSource();

        var call = StartCall(rig.Inner, caller.Token);
        await WaitUntil.TrueAsync(() => script.CallCount == 1, "the request to reach the server");
        await caller.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => call.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken));

        await WaitUntil.TrueAsync(() => rig.Clock.Pending.Contains(McpTaskTool.AbandonedCreationGrace), "the grace to be armed");

        rig.Clock.Advance(McpTaskTool.AbandonedCreationGrace);

        // Past the grace the request is cancelled, so the connection has nothing left to wait for: closing it ends
        // with the clock where it is. A request still held would keep it until the tool timeout.
        await rig.Catalog.DisposeAsync().AsTask().WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);
        script.Cancels.ShouldBe(0);
    }

    [Fact]
    public async Task A_closing_connection_cancels_a_task_that_is_being_opened()
    {
        var opening = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var script = new TaskScript { HeldCreation = opening.Task };
        await using var rig = await Rig.StartAsync(script);

        var call = StartCall(rig.Tool);
        await WaitUntil.TrueAsync(() => script.CallCount == 1, "the request to reach the server");

        var closing = rig.Catalog.DisposeAsync().AsTask();
        TextOf(await call.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken))
            .ShouldContain("was closed", Case.Sensitive);
        closing.IsCompleted.ShouldBeFalse("the connection waits for the task the server may have opened");

        opening.SetResult(Created("t-1", "0"));

        await closing.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);
        script.Cancels.ShouldBe(1);
    }

    [Theory]
    [InlineData("0", 1)]
    [InlineData("9223372036854775807", 20)]
    public async Task A_wait_a_poll_suggests_is_kept_between_the_bounds_too(string suggested, int expectedSeconds)
    {
        var script = new TaskScript
        {
            Created = Created("t-1", "5000"),
            Poll = poll => poll == 1 ? Working(suggested) : Completed(TextResult("done")),
        };
        await using var rig = await Rig.StartAsync(script);

        await rig.RunAsync(rig.Tool);

        rig.Clock.Steps.ShouldBe([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(expectedSeconds)]);
    }

    [Fact]
    public async Task A_poll_the_server_never_answers_is_cut_at_the_connection_timeout()
    {
        var script = new TaskScript { Poll = _ => null };
        await using var rig = await Rig.StartAsync(script);

        var call = StartCall(rig.Inner);

        for (var poll = 1; poll <= 3; poll++)
        {
            await WaitUntil.TrueAsync(() => rig.Clock.Pending.Contains(MinPoll), "the wait before the poll to be armed");
            rig.Clock.Advance(MinPoll);
            await WaitUntil.TrueAsync(
                () => script.Polls == poll && rig.Clock.Pending.Contains(ConnectionTimeout), "the poll and its limit");
            rig.Clock.Advance(ConnectionTimeout);
        }

        var failure = await Should.ThrowAsync<TraconException>(
            () => call.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken));
        failure.Message.ShouldContain("tasks/get", Case.Sensitive);
        await WaitUntil.TrueAsync(() => script.Cancels == 1, "the abandoned task to be cancelled");
    }

    [Fact]
    public async Task An_input_the_server_never_takes_is_cut_at_the_connection_timeout()
    {
        var script = new TaskScript { Poll = _ => InputRequired("k-1"), UpdateAnswer = null };
        await using var rig = await Rig.StartAsync(script);

        var call = StartCall(rig.Inner);
        await WaitUntil.TrueAsync(() => rig.Clock.Pending.Contains(MinPoll), "the wait before the poll to be armed");
        rig.Clock.Advance(MinPoll);
        await WaitUntil.TrueAsync(
            () => script.Updates == 1 && rig.Clock.Pending.Contains(ConnectionTimeout), "the update and its limit");
        rig.Clock.Advance(ConnectionTimeout);

        var failure = await Should.ThrowAsync<TraconException>(
            () => call.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken));
        failure.Message.ShouldContain("could not be sent", Case.Sensitive);
        await WaitUntil.TrueAsync(() => script.Cancels == 1, "the abandoned task to be cancelled");
    }

    [Fact]
    public async Task A_server_on_the_older_protocol_is_called_directly_though_it_offers_the_extension()
    {
        var script = new TaskScript { Direct = TextResult("direct") };
        await using var rig = await Rig.StartAsync(script, discover: ScriptedDiscover.Refuses);

        TextOf(await rig.Tool.InvokeAsync(NoArguments(), TestContext.Current.CancellationToken)).ShouldContain("direct");

        rig.Methods.ShouldContain("initialize", StringComparer.Ordinal, "the server refused server/discover");
        rig.Descriptor.Timeout.ShouldBeNull("the older protocol cannot run tasks");
        script.Polls.ShouldBe(0);
    }

    [Theory]
    [InlineData("00:00:30", 15)]
    [InlineData("00:01:50", 30)]
    [InlineData("00:02:00", 30)]
    [InlineData("01:00:00", 30)]
    public async Task A_server_silent_to_the_first_request_is_still_connected(string connectionTimeout, int windowSeconds)
    {
        // The SDK gives its initialization 60 seconds in all: a first window that reached them left no room for the
        // older handshake, and the server never connected.
        var window = TimeSpan.FromSeconds(windowSeconds);
        await using var rig = await Rig.StartAsync(
            new TaskScript { Direct = TextResult("direct") },
            discover: ScriptedDiscover.Ignores,
            connectionTimeout: TimeSpan.Parse(connectionTimeout, System.Globalization.CultureInfo.InvariantCulture),
            duringRefresh: async (clock, refresh) =>
            {
                await WaitUntil.TrueAsync(() => clock.Pending.Contains(window), "the window of the first request to be armed");
                clock.Advance(window);
                await refresh.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);
            });

        rig.Methods.ShouldContain("initialize", StringComparer.Ordinal);
        TextOf(await rig.Tool.InvokeAsync(NoArguments(), TestContext.Current.CancellationToken)).ShouldContain("direct");
    }

    [Fact]
    public async Task A_task_tool_hashes_the_definition_the_server_sent()
    {
        // The compiled agent's cache key holds this hash: a change to any part of the definition must reach it, the
        // wrapper of a task call included.
        const string Definition = """{"tools":[{"name":"echo","title":"Echo","annotations":{"readOnlyHint":true},"inputSchema":{"type":"object","properties":{}}}]}""";

        await using var direct = await Rig.StartAsync(new TaskScript { Tools = Definition }, enableTasks: false);
        await using var asTask = await Rig.StartAsync(new TaskScript { Tools = Definition });

        static string Hash(Rig rig) => rig.Catalog.ForTenant("default").GetBindingFingerprint("srv_echo").Split(':')[1];

        asTask.Descriptor.Timeout.ShouldBe(TaskTimeout, "the tool runs as a task");
        Hash(asTask).ShouldBe(Hash(direct));
    }

    [Fact]
    public async Task The_servers_error_text_is_cut_before_it_reaches_the_log()
    {
        var log = new CategoryRecorder();
        var script = new TaskScript
        {
            Poll = _ => ScriptedMcpServer.Error(new string('x', 100_000)),
            CancelAnswer = ScriptedMcpServer.Error(new string('y', 100_000)),
        };
        await using var rig = await Rig.StartAsync(script, loggerFactory: log);

        var failure = await Should.ThrowAsync<TraconException>(() => rig.RunAsync(rig.Inner));

        failure.InnerException.ShouldBeNull("the server's text does not travel with the error");
        await WaitUntil.TrueAsync(() => log.Entries("Tracon").Count(static entry => entry.Contains("did not cancel", StringComparison.Ordinal)) == 1, "the failed cancel to be logged");
        log.Entries("Tracon").Where(static entry => entry.Contains("tasks/get", StringComparison.Ordinal)).ShouldNotBeEmpty();
        log.Entries("Tracon").ShouldAllBe(static entry => entry.Length < 4000);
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

    /// <summary>A logger factory that keeps every entry, the exception included, with its category.</summary>
    private sealed class CategoryRecorder : ILoggerFactory
    {
        private readonly ConcurrentQueue<(string Category, string Entry)> _entries = new();

        public IReadOnlyList<string> Entries(string categoryPrefix)
            => [.. _entries.Where(entry => entry.Category.StartsWith(categoryPrefix, StringComparison.Ordinal)).Select(static entry => entry.Entry)];

        public ILogger CreateLogger(string categoryName) => new Recorder(categoryName, _entries);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private sealed class Recorder(string category, ConcurrentQueue<(string Category, string Entry)> sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => sink.Enqueue((category, formatter(state, exception) + exception?.ToString()));
        }
    }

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

        /// <summary>The answer to each <c>tasks/get</c>, by its number from 1; <see langword="null"/> never answers.</summary>
        public Func<int, string?> Poll { get; init; } = _ => Completed(TextResult("done"));

        /// <summary>The answer to a task call, held until the test completes it.</summary>
        public Task<string?>? HeldCreation { get; init; }

        /// <summary>The answer to <c>tasks/cancel</c>, held until the test completes it.</summary>
        public Task<string?>? HeldCancel { get; init; }

        /// <summary>The answer to <c>tasks/update</c>; <see langword="null"/> never answers.</summary>
        public string? UpdateAnswer { get; init; } = "{\"resultType\":\"complete\"}";

        /// <summary>The answer to <c>tools/list</c>.</summary>
        public string Tools { get; init; } = """{"tools":[{"name":"echo","inputSchema":{"type":"object","properties":{}}}]}""";

        public int CallCount
        {
            get
            {
                lock (Calls)
                {
                    return Calls.Count;
                }
            }
        }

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
                    return Task.FromResult<string?>(Tools);

                case "tools/call":
                    lock (Calls)
                    {
                        Calls.Add(parameters!.DeepClone());
                    }

                    var asTask = parameters?["_meta"]?["io.modelcontextprotocol/clientCapabilities"]?["extensions"]?["io.modelcontextprotocol/tasks"] is not null;

                    return asTask && HeldCreation is { } heldCreation ? heldCreation : Task.FromResult(asTask ? Created : Direct);

                case "tasks/get":
                    return Task.FromResult(Poll(Interlocked.Increment(ref _polls)));

                case "tasks/cancel":
                    Interlocked.Increment(ref _cancels);

                    return HeldCancel ?? Task.FromResult(CancelAnswer);

                case "tasks/update":
                    Interlocked.Increment(ref _updates);

                    return Task.FromResult(UpdateAnswer);

                default:
                    return Task.FromResult<string?>("{}");
            }
        }
    }

    /// <summary>A catalog connected to the scripted server, on a clock the test moves.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        private readonly ScriptedMcpServer _server;

        private Rig(ScriptedMcpServer server, McpToolCatalog catalog, InMemoryMcpServerStore servers, ManualClock clock)
        {
            _server = server;
            Catalog = catalog;
            Servers = servers;
            Clock = clock;

            var tools = catalog.ForTenant("default");
            tools.TryGet("srv_echo", out var declaration).ShouldBeTrue("the scripted server's tool is listed");
            Tool = (AIFunction)declaration;
            Descriptor = tools.Descriptors.ShouldHaveSingleItem();
        }

        public InMemoryMcpServerStore Servers { get; }

        /// <summary>The JSON-RPC methods the server received.</summary>
        public IReadOnlyList<string> Methods
        {
            get
            {
                lock (_server.Methods)
                {
                    return [.. _server.Methods];
                }
            }
        }

        /// <summary>Closes the connection the way the product does: a changed or removed server, or a stopping host.</summary>
        public async Task CloseAsync(string why)
        {
            if (string.Equals(why, "host stops", StringComparison.Ordinal))
            {
                await Catalog.DisposeAsync();

                return;
            }

            var definition = (await Servers.GetAsync("default", "srv", TestContext.Current.CancellationToken)).ShouldNotBeNull();

            switch (why)
            {
                case "deleted":
                    await Servers.DeleteAsync("default", "srv", TestContext.Current.CancellationToken);
                    break;

                case "disabled":
                    await Servers.SaveAsync(definition with { Enabled = false }, TestContext.Current.CancellationToken);
                    break;

                default:
                    await Servers.SaveAsync(
                        definition with { Headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["X-Changed"] = "1" } },
                        TestContext.Current.CancellationToken);
                    break;
            }

            await Catalog.RefreshAsync(TestContext.Current.CancellationToken).AsTask()
                .WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);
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
            int? maxResponseBytes = null,
            ScriptedDiscover discover = ScriptedDiscover.Answers,
            TimeSpan? connectionTimeout = null,
            ILoggerFactory? loggerFactory = null,
            Func<ManualClock, Task, Task>? duringRefresh = null)
        {
            var server = ScriptedMcpServer.Start(
                (method, parameters, _, _) => script.AnswerAsync(method, parameters), capabilities, discover: discover);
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
                ConnectionTimeout = connectionTimeout ?? ConnectionTimeout,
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
                loggerFactory ?? NullLoggerFactory.Instance,
                new McpOAuthTokenCacheRegistry(),
                new AllowAllToolAuthorizationHandler(),
                McpToolPolicyTestGates.Open(),
                McpToolPolicyTestGates.NoApprovalPolicies(),
                NoOpToolArgumentsValidator.Instance,
                attribution: null,
                egressGuard: new EgressSocketGuard(static () => new EgressAddressPolicy(AllowPrivateNetworkTargets: true, AllowLoopback: true)),
                timeProvider: clock);

            var refresh = catalog.RefreshAsync(TestContext.Current.CancellationToken).AsTask();

            if (duringRefresh is not null)
            {
                await duringRefresh(clock, refresh);
            }

            await refresh;

            return new Rig(server, catalog, servers, clock);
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
