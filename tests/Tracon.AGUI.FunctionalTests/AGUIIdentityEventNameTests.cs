using System.Net;
using AGUI.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AGUI.FunctionalTests.Infrastructure;
using Tracon.Testing;

namespace Tracon.AGUI.FunctionalTests;

/// <summary>
/// The names the AG-UI stream adds to the protocol are wire names: an installation that set its identity name shows that
/// name in the browser, and its run records keep the stored custom type.
/// </summary>
public sealed class AGUIIdentityEventNameTests
{
    private const string BackendTool = "lookup_order";
    private const string Agent = "identity-agui-agent";

    [Fact]
    public async Task The_run_event_and_the_generated_message_ids_carry_the_identity_name()
    {
        await using var host = await AGUITestHost.StartAsync(builder => builder
            .AddAgent(TestAgents.Definition("echo-agent", "echo"))
            .Services.Configure<TraconOptions>(static options => options.Identity.Name = "acme"));

        var response = await host.RunAsync("echo-agent", AGUIInputs.User("t-identity", "hello", "r1"));

        response.Status.ShouldBe(HttpStatusCode.OK, response.Body);

        response.Events.OfType<CustomEvent>().Select(static e => e.Name).ShouldBe(["acme.run", "acme.context"]);
        var custom = response.Events.OfType<CustomEvent>().First();
        custom.Value!.Value.GetProperty("runId").GetGuid().ShouldNotBe(Guid.Empty);
        response.Events.OfType<TextMessageStartEvent>().ShouldNotBeEmpty();
        response.Events.OfType<TextMessageStartEvent>()
            .ShouldAllBe(static start => start.MessageId.StartsWith("acme-message-", StringComparison.Ordinal));
        response.Body.ShouldNotContain("tracon.", Case.Sensitive, "the default name is no wire name of this installation");
        response.Body.ShouldNotContain("tracon-", Case.Sensitive);
    }

    [Fact]
    public async Task The_protocol_prefix_names_the_events_when_it_is_set_on_its_own()
    {
        await using var host = await AGUITestHost.StartAsync(builder => builder
            .AddAgent(TestAgents.Definition("echo-agent", "echo"))
            .Services.Configure<TraconOptions>(static options =>
            {
                options.Identity.Name = "acme";
                options.Identity.ProtocolPrefix = "chat";
            }));

        var response = await host.RunAsync("echo-agent", AGUIInputs.User("t-prefix", "hello", "r1"));

        response.Status.ShouldBe(HttpStatusCode.OK, response.Body);
        response.Events.OfType<CustomEvent>().Select(static e => e.Name).ShouldBe(["chat.run", "chat.context"]);
    }

    [Fact]
    public async Task A_held_back_client_call_is_announced_under_the_identity_name_and_recorded_under_the_stored_type()
    {
        var model = new FakeModelProvider("mixed-model")
            .CallsTools((BackendTool, null), (TestAgents.OpenPage, new { url = "https://example.test" }))
            .CallsTool(TestAgents.OpenPage, new { url = "https://example.test" })
            .EchoesLastToolResult("Final: ");

        await using var host = await AGUITestHost.StartAsync(builder => builder
            .AddModelProvider(model)
            .AddTool(Microsoft.Extensions.AI.AIFunctionFactory.Create(() => "order 7 shipped", BackendTool, "Looks an order up."))
            .AddClientTool(TestAgents.OpenPage, "Opens a page in the user's browser.", System.Text.Json.JsonDocument.Parse(TestAgents.OpenPageSchema).RootElement.Clone())
            .AddAgent(TestAgents.Definition(Agent, "mixed-model", BackendTool, TestAgents.OpenPage))
            .Services.Configure<TraconOptions>(static options => options.Identity.Name = "acme"));

        var response = await host.RunAsync(
            Agent,
            AGUIInputs.User("t-withheld", "look up order 7 and open the page", "r1", [AGUIInputs.Tool(TestAgents.OpenPage)]));

        response.Status.ShouldBe(HttpStatusCode.OK, response.Body);

        var names = response.Events.OfType<CustomEvent>().Select(static custom => custom.Name).ToList();

        names.ShouldBe(["acme.run", "acme.context", "acme.client_call_withheld"]);

        var runId = response.Events.OfType<CustomEvent>().First().Value!.Value.GetProperty("runId").GetGuid();
        var store = host.Services.GetRequiredService<IRunStore>();
        var recorded = new List<string>();

        await foreach (var runEvent in store.ReadEventsAsync(runId, 0, TestContext.Current.CancellationToken))
        {
            if (runEvent is { Type: RunEventType.Custom, CustomType: { } customType })
            {
                recorded.Add(customType);
            }
        }

        recorded.Count(static type => string.Equals(type, RunEventCustomTypes.ClientCallWithheld, StringComparison.Ordinal))
            .ShouldBe(1, "the stored type is not a wire name");
    }
}
