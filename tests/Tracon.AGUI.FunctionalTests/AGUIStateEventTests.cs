using System.Net;
using System.Text.Json;
using AGUI.Abstractions;
using Tracon.AGUI.FunctionalTests.Infrastructure;
using Tracon.Testing;

namespace Tracon.AGUI.FunctionalTests;

/// <summary>
/// The result of a server-side tool the host named becomes <c>STATE_SNAPSHOT</c> or <c>STATE_DELTA</c>
/// (<see cref="TraconAGUIOptions.StateSnapshotTools"/>, <see cref="TraconAGUIOptions.StateDeltaTools"/>).
/// </summary>
/// <remarks>
/// Only code that the host named can change the screen's state. A result that is not a state sends no event and the run
/// goes on.
/// </remarks>
public sealed class AGUIStateEventTests
{
    private const string Agent = "cart-agent";
    private const string Provider = "cart-model";

    [Fact]
    public async Task A_snapshot_tools_result_follows_its_tool_call_result_as_STATE_SNAPSHOT()
    {
        var model = new FakeModelProvider(Provider).CallsTool("add_to_cart", new { item = "apple" }).RespondsWith("Added.");
        await using var host = await StartAsync(model, static options => options.StateSnapshotTools.Add("add_to_cart"));

        var response = await host.RunAsync(Agent, AGUIState.With("t-snap", "r1", "add an apple", state: null));

        response.Status.ShouldBe(HttpStatusCode.OK, response.Body);
        response.Types[^1].ShouldBe("RUN_FINISHED", response.Body);

        var snapshot = response.Events.OfType<StateSnapshotEvent>().ShouldHaveSingleItem().Snapshot;
        snapshot.GetProperty("cart").GetInt32().ShouldBe(3);

        response.Types.ToList().IndexOf("STATE_SNAPSHOT")
            .ShouldBe(response.Types.ToList().IndexOf("TOOL_CALL_RESULT") + 1);
        response.Events.ShouldAllBe(static e => e.RawEvent == null);
        response.Body.ShouldNotContain("rawEvent", Case.Sensitive);

        // The model reads the result as it always did.
        var read = model.Requests[1].Messages.SelectMany(static message => message.Contents)
            .OfType<Microsoft.Extensions.AI.FunctionResultContent>().Single().Result!.ToString()!;
        JsonDocument.Parse(read).RootElement.GetProperty("cart").GetInt32().ShouldBe(3);
    }

    [Fact]
    public async Task A_string_result_that_holds_JSON_is_read_as_that_JSON()
    {
        var model = new FakeModelProvider(Provider).CallsTool("cart_text").RespondsWith("Added.");
        await using var host = await StartAsync(model, static options => options.StateSnapshotTools.Add("cart_text"));

        var response = await host.RunAsync(Agent, AGUIState.With("t-text", "r1", "add", state: null));

        response.Events.OfType<StateSnapshotEvent>().ShouldHaveSingleItem().Snapshot.GetProperty("cart").GetInt32().ShouldBe(4);
    }

    [Fact]
    public async Task A_delta_tools_patch_is_STATE_DELTA()
    {
        var model = new FakeModelProvider(Provider).CallsTool("patch_cart").RespondsWith("Patched.");
        await using var host = await StartAsync(model, static options => options.StateDeltaTools.Add("patch_cart"));

        var response = await host.RunAsync(Agent, AGUIState.With("t-delta", "r1", "patch", state: null));

        var delta = response.Events.OfType<StateDeltaEvent>().ShouldHaveSingleItem().Delta;
        delta.ValueKind.ShouldBe(JsonValueKind.Array);
        delta[0].GetProperty("op").GetString().ShouldBe("replace");
        delta[0].GetProperty("path").GetString().ShouldBe("/cart");
        response.Events.OfType<StateSnapshotEvent>().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("plain_text", false)]
    [InlineData("patch_cart", false)]
    [InlineData("big_result", false)]
    [InlineData("failing_tool", false)]
    [InlineData("nothing_tool", false)]
    [InlineData("add_to_cart", true)]
    [InlineData("bad_patch", true)]
    public async Task A_result_that_is_not_a_state_sends_no_event_and_the_run_finishes(string tool, bool delta)
    {
        var model = new FakeModelProvider(Provider).CallsTool(tool).RespondsWith("Done.");
        await using var host = await StartAsync(model, options =>
        {
            var tools = delta ? options.StateDeltaTools : options.StateSnapshotTools;
            tools.Add(tool);

            // patch_cart returns an array: a snapshot takes it, so the snapshot row for it expects one.
        });

        var response = await host.RunAsync(Agent, AGUIState.With("t-not", "r1", "go", state: null));

        response.Status.ShouldBe(HttpStatusCode.OK, response.Body);
        response.Types[^1].ShouldBe("RUN_FINISHED", response.Body);
        response.Events.OfType<StateDeltaEvent>().ShouldBeEmpty();

        if (string.Equals(tool, "patch_cart", StringComparison.Ordinal))
        {
            // An array is a JSON value: as a snapshot it is a state.
            response.Events.OfType<StateSnapshotEvent>().ShouldHaveSingleItem();

            return;
        }

        response.Events.OfType<StateSnapshotEvent>().ShouldBeEmpty();
        host.Logs.Lines.ShouldContain(line => line.StartsWith("Warning", StringComparison.Ordinal)
            && line.Contains($"state tool '{tool}'", StringComparison.Ordinal));
        host.Logs.Lines.ShouldAllBe(static line => !line.Contains("RESULT-CANARY", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_tool_the_host_did_not_name_sends_no_state_event()
    {
        var model = new FakeModelProvider(Provider).CallsTool("add_to_cart").RespondsWith("Added.");
        await using var host = await StartAsync(model, static options => options.StateSnapshotTools.Add("cart_text"));

        var response = await host.RunAsync(Agent, AGUIState.With("t-unnamed", "r1", "add", state: null));

        response.Events.OfType<ToolCallResultEvent>().ShouldHaveSingleItem();
        response.Events.OfType<StateSnapshotEvent>().ShouldBeEmpty();
    }

    [Fact]
    public async Task Two_state_tools_of_one_turn_send_their_events_in_result_order()
    {
        var model = new FakeModelProvider(Provider)
            .CallsTools(("add_to_cart", null), ("patch_cart", null))
            .RespondsWith("Both.");

        await using var host = await StartAsync(model, static options =>
        {
            options.StateSnapshotTools.Add("add_to_cart");
            options.StateDeltaTools.Add("patch_cart");
        });

        var response = await host.RunAsync(Agent, AGUIState.With("t-two", "r1", "both", state: null));

        var states = response.Events.Where(static e => e is StateSnapshotEvent or StateDeltaEvent).ToList();
        var results = response.Events.OfType<ToolCallResultEvent>().ToList();

        states.Count.ShouldBe(2);
        results.Count.ShouldBe(2);
        response.Events.ToList().IndexOf(states[0]).ShouldBe(response.Events.ToList().IndexOf(results[0]) + 1);
        response.Events.ToList().IndexOf(states[1]).ShouldBe(response.Events.ToList().IndexOf(results[1]) + 1);
    }

    [Fact]
    public async Task An_approved_state_tool_sends_its_state_from_the_run_that_resumes_it()
    {
        var model = new FakeModelProvider(Provider).CallsTool("approved_add").RespondsWith("Added.");
        await using var host = await StartAsync(model, static options => options.StateSnapshotTools.Add("approved_add"));

        var first = await host.RunAsync(Agent, AGUIState.With("t-approve", "r1", "add", state: null));
        var interrupt = first.Interrupts.ShouldHaveSingleItem();
        first.Events.OfType<StateSnapshotEvent>().ShouldBeEmpty();

        var second = await host.RunAsync(
            Agent,
            AGUIInputs.With("t-approve", "r2", [], resume: [AGUIInputs.Resolved(interrupt.Id, new { approved = true })]));

        second.Status.ShouldBe(HttpStatusCode.OK, second.Body);
        second.Events.OfType<StateSnapshotEvent>().ShouldHaveSingleItem().Snapshot.GetProperty("cart").GetInt32().ShouldBe(9);
    }

    private static Task<AGUITestHost> StartAsync(FakeModelProvider model, Action<TraconAGUIOptions> configure)
        => AGUITestHost.StartAsync(
            builder => builder
                .AddModelProvider(model)
                .AddTool((Func<object>)(static () => new { cart = 3 }), name: "add_to_cart", description: "Adds.")
                .AddTool((Func<string>)(static () => """{"cart":4}"""), name: "cart_text", description: "Adds, as text.")
                .AddTool(
                    (Func<object>)(static () => new[] { new { op = "replace", path = "/cart", value = 5 } }),
                    name: "patch_cart",
                    description: "Patches.")
                .AddTool((Func<object>)(static () => new { op = "replace" }), name: "bad_patch", description: "Not a patch.")
                .AddTool((Func<string>)(static () => "RESULT-CANARY added"), name: "plain_text", description: "Says.")
                .AddTool(
                    (Func<string>)(static () => $$"""{"items":["{{string.Concat(Enumerable.Repeat("RESULT-CANARY ", 20))}}"]}"""),
                    name: "big_result",
                    description: "Too big.",
                    configure: static options => options.MaxOutputBytes = 128)
                .AddTool((Func<object>)(static () => throw new InvalidOperationException("boom")), name: "failing_tool", description: "Fails.")
                .AddTool((Func<object?>)(static () => null), name: "nothing_tool", description: "Returns nothing.")
                .AddTool(
                    (Func<object>)(static () => new { cart = 9 }),
                    name: "approved_add",
                    description: "Adds after approval.",
                    configure: static options => options.RequiresApproval = true)
                .AddAgent(TestAgents.Definition(
                    Agent,
                    Provider,
                    "add_to_cart",
                    "cart_text",
                    "patch_cart",
                    "bad_patch",
                    "plain_text",
                    "big_result",
                    "failing_tool",
                    "nothing_tool",
                    "approved_add")),
            configureAGUI: configure);
}
