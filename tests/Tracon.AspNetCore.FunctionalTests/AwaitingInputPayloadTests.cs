using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.WorkflowResponseHarness;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// With tool payloads off, the closing event of a waiting workflow still names its requests (two ids, no content), and the
/// closing event of a root agent run that waits for a tool approval still carries nothing.
/// </summary>
/// <remarks>
/// The same event type closes both waits, so the exemption cannot be by type: an agent's payload names a tool and can
/// carry what a presenter resolved from its arguments, which is what the option keeps out.
/// </remarks>
public sealed class AwaitingInputPayloadTests
{
    private const string Canary = "CANARY-ORDER-7788";

    [Fact]
    public async Task The_closing_event_of_a_waiting_workflow_names_its_request_with_tool_payloads_off()
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync(configureServices: PayloadsOff);

        var (runId, requestId) = await RunToAwaitAsync(host, BranchFlow);

        var events = await OutputTruncationTests.EventsAsync(host, runId);

        // The request event is the other exemption, and it is not content-free: it carries what is asked.
        events.Single(static e => e.Type == RunEventType.WorkflowRequest)
            .Payload.ShouldNotBeNull().ShouldContain("the draft", Case.Sensitive);

        var closing = events.Single(static e => e.Type == RunEventType.RunAwaitingInput);

        using var payload = JsonDocument.Parse(closing.Payload.ShouldNotBeNull());
        var item = payload.RootElement.EnumerateArray().ShouldHaveSingleItem();

        item.GetProperty("requestId").GetString().ShouldBe(requestId);
        item.GetProperty("portId").GetString().ShouldBe(Port);
        item.EnumerateObject().Select(static property => property.Name).ShouldBe(["requestId", "portId"], ignoreOrder: true);
    }

    [Fact]
    public async Task An_agent_run_that_waits_for_an_approval_keeps_its_payload_out_with_tool_payloads_off()
    {
        var provider = new FakeModelProvider("orders").CallsTool("cancel_order", new { orderId = Canary });

        await using var host = await TraconTestHost.StartAsync(
            builder =>
            {
                builder.AddModelProvider(provider)
                    .AddAgent(new AgentDefinition
                    {
                        Name = "clerk",
                        Instructions = "Cancel orders.",
                        Model = new ModelBinding { Provider = "orders", Model = "orders-1" },
                        ToolNames = ["cancel_order"],
                        Origin = AgentDefinitionOrigin.Code,
                    })
                    .AddTool(
                        (Func<string, string>)(orderId => $"{orderId} canceled."),
                        name: "cancel_order",
                        description: "Cancels an order.",
                        configure: options => options.RequiresApproval = true);
            },
            configureServices: PayloadsOff);

        using var response = await host.Client.PostAsJsonAsync(
            "/tracon/api/agents/clerk/run",
            new AgentRunRequest { Message = "cancel it", SessionId = "approval-session" });

        _ = await response.Content.ReadAsStringAsync();

        var run = (await host.Services.GetRequiredService<IRunStore>().QueryRunsAsync(new RunQuery { Take = 5 }))
            .ShouldHaveSingleItem();

        run.Status.ShouldBe(RunStatus.AwaitingApproval);

        var events = await OutputTruncationTests.EventsAsync(host, run.Id);
        var closing = events.Single(static e => e.Type == RunEventType.RunAwaitingInput);

        closing.Payload.ShouldBeNull();
        events.ShouldAllBe(e => !(e.Payload ?? string.Empty).Contains(Canary, StringComparison.Ordinal));
    }

    private static void PayloadsOff(IServiceCollection services)
        => services.Configure<TraconOptions>(static options => options.RunRecording.RecordToolPayloads = false);
}
