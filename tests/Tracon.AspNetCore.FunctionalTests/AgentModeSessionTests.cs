using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.AI;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A harness agent's mode is kept in the session, and the definition that names the modes can change between two
/// turns of one session.
/// </summary>
/// <remarks>
/// The framework's mode provider checks a restored mode against its configured list and falls back to the default
/// mode. Tracon relies on that behavior: without it, renaming a mode would break every open session of the agent.
/// This test holds the reliance, so a framework upgrade that drops the fallback shows here.
/// </remarks>
public sealed class AgentModeSessionTests
{
    private const string Provider = "mode-model";
    private const string Model = "mode-1";
    private const string AgentName = "moded";

    [Fact]
    public async Task A_session_keeps_its_mode_while_the_definition_names_it_and_falls_back_to_the_default_when_it_does_not()
    {
        var model = new FakeModelProvider(Provider)
            .WithModel(new ModelDescriptor { Name = Model })
            .ForModel(Model, static cfg => cfg
                .CallsTool("mode_set", new { mode = "write" })
                .RespondsWith("switched")
                .CallsTool("mode_get")
                .RespondsWith("asked")
                .CallsTool("mode_get")
                .RespondsWith("asked again"));
        await using var host = await TraconTestHost.StartAsync(builder => builder.AddModelProvider(model));

        await SaveAsync(host, HttpMethod.Post, "review", "write", defaultMode: "review");
        await RunAsync(host, "session-1");

        // The control: a new version that still names the mode keeps the session in it.
        await SaveAsync(host, HttpMethod.Put, "write", "review", defaultMode: "review");
        await RunAsync(host, "session-1");

        ModeGetResult(model.Requests[3]).ShouldBe("write");

        await SaveAsync(host, HttpMethod.Put, "draft", "publish", defaultMode: "publish");
        await RunAsync(host, "session-1");

        ModeGetResult(model.Requests[5]).ShouldBe("publish");
    }

    // The request after a mode_get call carries its result, the last one of the history.
    private static string? ModeGetResult(Tracon.Testing.FakeModelRequest request)
        => request.Messages.SelectMany(static message => message.Contents)
            .OfType<FunctionResultContent>()
            .Last()
            .Result?.ToString();

    private static async Task SaveAsync(TraconTestHost host, HttpMethod method, string first, string second, string defaultMode)
    {
        var request = new AgentDefinitionRequest
        {
            Name = AgentName,
            Instructions = "Follow your mode.",
            Model = new ModelBinding { Provider = Provider, Model = Model },
            Harness = new HarnessSettings
            {
                DisableTodoProvider = true,
                Modes =
                [
                    new AgentModeSettings { Name = first, Instructions = $"You are in {first}." },
                    new AgentModeSettings { Name = second, Instructions = $"You are in {second}." },
                ],
                DefaultMode = defaultMode,
            },
        };
        var uri = method == HttpMethod.Post ? "/tracon/api/agents" : $"/tracon/api/agents/{AgentName}";
        using var message = new HttpRequestMessage(method, new Uri(uri, UriKind.Relative)) { Content = JsonContent.Create(request) };
        using var response = await host.Client.SendAsync(message, TestContext.Current.CancellationToken);

        response.IsSuccessStatusCode.ShouldBeTrue(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    private static async Task RunAsync(TraconTestHost host, string session)
    {
        using var response = await host.Client.PostAsJsonAsync(
            new Uri($"/tracon/api/agents/{AgentName}/run", UriKind.Relative),
            new AgentRunRequest { Message = "go", SessionId = session },
            TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        body.ShouldNotContain("RunFailed");
    }
}
