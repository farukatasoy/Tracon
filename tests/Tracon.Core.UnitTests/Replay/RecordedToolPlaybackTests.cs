using Microsoft.Extensions.AI;

namespace Tracon.Core.UnitTests.Replay;

/// <summary>
/// <see cref="RecordedToolPlayback"/>'s mismatch-policy contract:
/// replay's <see cref="ToolPlaybackMismatchPolicy.Stop"/> behavior must stay
/// unchanged, and continuation's <see cref="ToolPlaybackMismatchPolicy.RunLive"/>
/// must run the real tool body for a call with no recorded result — this is
/// the first (and most likely) failure mode.
/// </summary>
public sealed class RecordedToolPlaybackTests
{
    [Fact]
    public async Task Matched_call_returns_the_recorded_result_under_either_policy()
    {
        var record = Record("weather", "city=Paris", result: "sunny");
        var liveCalls = 0;
        var function = CountingFunction("weather", () => liveCalls++);

        foreach (var policy in new[] { ToolPlaybackMismatchPolicy.Stop, ToolPlaybackMismatchPolicy.RunLive })
        {
            liveCalls = 0;
            var playback = new RecordedToolPlayback([record], policy);
            var wrapped = playback.Wrap(function);

            var result = await wrapped.InvokeAsync(Arguments("city", "Paris"), TestContext.Current.CancellationToken);

            result.ShouldBe("sunny");
            liveCalls.ShouldBe(0);
            playback.Mismatch.ShouldBeNull();
        }
    }

    [Fact]
    public async Task Stop_policy_records_the_mismatch_and_never_runs_the_real_body()
    {
        var liveCalls = 0;
        var function = CountingFunction("weather", () => liveCalls++);
        var playback = new RecordedToolPlayback([], ToolPlaybackMismatchPolicy.Stop);
        var wrapped = playback.Wrap(function);

        var result = await wrapped.InvokeAsync(Arguments("city", "Paris"), TestContext.Current.CancellationToken);

        liveCalls.ShouldBe(0);
        playback.Mismatch.ShouldNotBeNull();
        Should.Throw<ReplayToolMismatchException>(() => playback.ThrowIfMismatched());

        // The marker string, not the tool's real result — the loop was cut,
        // this text is only ever visible in the stream.
        result.ShouldBeOfType<string>().ShouldContain("Replay stopped");
    }

    [Fact]
    public async Task RunLive_policy_runs_the_real_body_on_a_mismatch_and_records_no_mismatch()
    {
        var liveCalls = 0;
        var function = CountingFunction("weather", () => liveCalls++, liveResult: "live-sunny");

        // Empty ledger: every call is, by definition, past the interruption point.
        var playback = new RecordedToolPlayback([], ToolPlaybackMismatchPolicy.RunLive);
        var wrapped = playback.Wrap(function);

        var result = await wrapped.InvokeAsync(Arguments("city", "Paris"), TestContext.Current.CancellationToken);

        liveCalls.ShouldBe(1);

        // The real tool body ran; AIFunctionFactory serializes a delegate's
        // return value, so the live result is not the SAME string instance
        // (or even the same CLR type) as the recorded one -- only its text matters here.
        result.ShouldNotBeNull().ToString()!.ShouldContain("live-sunny");
        playback.Mismatch.ShouldBeNull();
        Should.NotThrow(() => playback.ThrowIfMismatched());
    }

    [Fact]
    public async Task RunLive_policy_is_a_hybrid_earlier_calls_replay_later_calls_run_live()
    {
        // Only the FIRST of two identical calls was recorded -- the second
        // happened after the interruption point.
        var record = Record("weather", "city=Paris", result: "recorded-sunny");
        var liveCalls = 0;
        var function = CountingFunction("weather", () => liveCalls++, liveResult: "live-sunny");
        var playback = new RecordedToolPlayback([record], ToolPlaybackMismatchPolicy.RunLive);
        var wrapped = playback.Wrap(function);

        var first = await wrapped.InvokeAsync(Arguments("city", "Paris"), TestContext.Current.CancellationToken);
        var second = await wrapped.InvokeAsync(Arguments("city", "Paris"), TestContext.Current.CancellationToken);

        first.ShouldBe("recorded-sunny");
        second.ShouldNotBeNull().ToString()!.ShouldContain("live-sunny");
        liveCalls.ShouldBe(1);
        playback.Mismatch.ShouldBeNull();
    }

    [Fact]
    public async Task RunLive_policy_still_replays_the_recorded_error_for_a_matched_failed_call()
    {
        var record = Record("weather", "city=Paris", result: null, error: "provider unavailable");
        var liveCalls = 0;
        var function = CountingFunction("weather", () => liveCalls++);
        var playback = new RecordedToolPlayback([record], ToolPlaybackMismatchPolicy.RunLive);
        var wrapped = playback.Wrap(function);

        await Should.ThrowAsync<TraconException>(
            () => wrapped.InvokeAsync(Arguments("city", "Paris"), TestContext.Current.CancellationToken).AsTask());

        liveCalls.ShouldBe(0);
    }

    [Fact]
    public async Task A_live_mcp_tool_call_is_recorded_so_the_next_link_replays_its_answer()
    {
        // 🚨 A remote MCP tool answers with AIContent blocks. ToolResultText
        // could not read those, so the ledger entry was written with a null
        // Result: the next fallback link asking the same question replayed
        // "nothing" instead of the tool's real answer, and never ran the tool
        // again to find out.
        var playback = new RecordedToolPlayback(
            [], ToolPlaybackMismatchPolicy.RunLive, recordLiveCalls: true);

        var first = playback.Wrap(new ContentResultFunction("weather", new TextContent("live-sunny")));
        var second = playback.Wrap(new ContentResultFunction("weather", new TextContent("never-runs")));

        await first.InvokeAsync(Arguments("city", "Paris"), TestContext.Current.CancellationToken);

        var replayed = await second.InvokeAsync(Arguments("city", "Paris"), TestContext.Current.CancellationToken);

        replayed.ShouldNotBeNull().ToString()!.ShouldContain("live-sunny", Case.Sensitive);
    }

    [Fact]
    public async Task HasRecord_only_looks_and_the_player_still_takes_the_record()
    {
        var liveCalls = 0;
        var playback = new RecordedToolPlayback([Record("weather", "city=Paris", result: "sunny")], ToolPlaybackMismatchPolicy.RunLive);
        var wrapped = playback.Wrap(CountingFunction("weather", () => liveCalls++));

        playback.HasRecord("weather", Arguments("city", "Paris")).ShouldBeTrue();
        playback.HasRecord("weather", Arguments("city", "Paris")).ShouldBeTrue("a look consumed the record");

        (await wrapped.InvokeAsync(Arguments("city", "Paris"), TestContext.Current.CancellationToken)).ShouldBe("sunny");
        liveCalls.ShouldBe(0);
        playback.HasRecord("weather", Arguments("city", "Paris")).ShouldBeFalse("the player took the one record");
    }

    [Fact]
    public void HasRecord_needs_the_same_tool_and_every_argument_value()
    {
        var playback = new RecordedToolPlayback([Record("weather", "city=Paris", result: "sunny")], ToolPlaybackMismatchPolicy.RunLive);

        playback.HasRecord("weather", Arguments("city", "Lyon")).ShouldBeFalse();
        playback.HasRecord("forecast", Arguments("city", "Paris")).ShouldBeFalse();
    }

    [Fact]
    public async Task HasRecord_does_not_count_an_entry_a_live_call_wrote_back()
    {
        // A fallback ledger starts empty and holds only what this process ran: none of it is a record of an earlier run.
        var playback = new RecordedToolPlayback([], ToolPlaybackMismatchPolicy.RunLive, recordLiveCalls: true);

        await playback.Wrap(CountingFunction("weather", static () => { }))
            .InvokeAsync(Arguments("city", "Paris"), TestContext.Current.CancellationToken);

        playback.HasRecord("weather", Arguments("city", "Paris")).ShouldBeFalse();
    }

    [Fact]
    public void The_player_hands_its_ledger_to_a_caller_that_asks_and_everything_else_comes_from_the_tool()
    {
        var playback = new RecordedToolPlayback([], ToolPlaybackMismatchPolicy.RunLive);
        var inner = new ApprovalRequiredAIFunction(CountingFunction("weather", static () => { }));
        var wrapped = playback.Wrap(inner);

        wrapped.GetService<RecordedToolPlayback>().ShouldBeSameAs(playback);
        wrapped.GetService<ApprovalRequiredAIFunction>().ShouldBeSameAs(inner);
    }

    private static AIFunctionArguments Arguments(string key, string value)
        => new(StringComparer.Ordinal) { [key] = value };

    private static ToolInvocationRecord Record(string toolName, string? arguments, string? result, string? error = null)
        => new()
        {
            Id = Guid.NewGuid(),
            RunId = Guid.NewGuid(),
            ToolName = toolName,
            Arguments = arguments,
            Result = result,
            Error = error,
            CreatedAt = DateTimeOffset.UtcNow,
        };

    private static AIFunction CountingFunction(string name, Action onLiveCall, string liveResult = "live-result")
        => AIFunctionFactory.Create(
            (string city) =>
            {
                onLiveCall();
                return liveResult;
            },
            name);

    /// <summary>
    /// A tool answering the way <c>McpClientTool</c> does — one
    /// <see cref="AIContent"/> block — instead of a bare string.
    /// </summary>
    private sealed class ContentResultFunction(string name, AIContent result) : AIFunction
    {
        private static readonly System.Text.Json.JsonElement CitySchema =
            System.Text.Json.JsonDocument.Parse(
                """{"type":"object","properties":{"city":{"type":"string"}}}""").RootElement;

        public override string Name { get; } = name;

        public override string Description => string.Empty;

        public override System.Text.Json.JsonElement JsonSchema => CitySchema;

        protected override ValueTask<object?> InvokeCoreAsync(
            AIFunctionArguments arguments, CancellationToken cancellationToken)
            => new(result);
    }
}
