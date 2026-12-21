using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.TwoNode.IntegrationTests.Infrastructure;

namespace Tracon.TwoNode.IntegrationTests;

/// <summary>
/// Proves that a message injected via <c>POST /api/runs/{runId}/inject</c> on node B reaches the
/// executing run on node A on its very next model call without waiting for a heartbeat.
/// </summary>
public abstract partial class TwoNodeAcceptanceContract
{
    [Fact]
    public async Task Inject_on_the_other_node_reaches_the_running_tool_loop_without_heartbeat()
    {
        var toolEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTool = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new SteeringProbeModelProvider("steering-probe");
        const string injectedAgent = "steer-two-node";
        const string injectedMessage = "cross-node-steering-message";

        // Reconciliation is deliberately OFF: delivery uses the shared run_injections table, never a heartbeat.
        await using var pair = await TwoNodeCluster.StartAsync(
            NewDatabase(),
            configure: builder => builder.AddModelProvider(model),
            configureA: builder =>
            {
                builder.AddTool(
                    (Func<Task<string>>)(async () =>
                    {
                        toolEntered.TrySetResult();
                        await releaseTool.Task.WaitAsync(TimeSpan.FromSeconds(15));
                        return "tool-finished";
                    }),
                    name: "wait_step",
                    description: "Pauses until the other node injects a message.");
                builder.AddAgent(new AgentDefinition
                {
                    Name = injectedAgent,
                    Description = "Two-node injectable agent",
                    Instructions = "Call wait_step then answer.",
                    Model = new ModelBinding { Provider = "steering-probe", Model = "m1" },
                    ToolNames = ["wait_step"],
                    AllowMessageInjection = true,
                    Origin = AgentDefinitionOrigin.Code,
                });
            },
            configureB: builder => builder.AddAgent(new AgentDefinition
            {
                Name = injectedAgent,
                Description = "Two-node injectable agent",
                Instructions = "Call wait_step then answer.",
                Model = new ModelBinding { Provider = "steering-probe", Model = "m1" },
                ToolNames = ["wait_step"],
                AllowMessageInjection = true,
                Origin = AgentDefinitionOrigin.Code,
            }),
            reconciliation: false);

        var running = pair.A.Client.PostAsJsonAsync(
            $"/tracon/api/agents/{injectedAgent}/run",
            new { message = "start", stream = false });

        try
        {
            await toolEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));

            var runs = await pair.A.Client.GetFromJsonAsync<JsonElement>("/tracon/api/runs");
            var runId = runs.EnumerateArray()
                .First(e => string.Equals(e.GetProperty("agentName").GetString(), injectedAgent, StringComparison.Ordinal))
                .GetProperty("id")
                .GetGuid();

            using var injectResponse = await pair.B.Client.PostAsJsonAsync(
                $"/tracon/api/runs/{runId}/inject",
                new { text = injectedMessage });

            injectResponse.StatusCode.ShouldBe(HttpStatusCode.Accepted, await injectResponse.Content.ReadAsStringAsync());

            releaseTool.TrySetResult();

            using var runResponse = await running;
            runResponse.StatusCode.ShouldBe(HttpStatusCode.OK, await runResponse.Content.ReadAsStringAsync());
            var body = await runResponse.Content.ReadAsStringAsync();
            body.ShouldContain("cross-node-ok");
            body.ShouldNotContain(injectedMessage);

            model.SecondCallMessages.ShouldContain(static m => m.Contains(injectedMessage, StringComparison.Ordinal));

            var list = await pair.B.Client.GetFromJsonAsync<JsonElement>($"/tracon/api/runs/{runId}/injections");
            list[0].GetProperty("status").GetString().ShouldBe("delivered");
        }
        finally
        {
            releaseTool.TrySetResult();
            await running;
        }
    }

    private sealed class SteeringProbeModelProvider(string name) : IModelProvider
    {
        public string Name => name;
        public IReadOnlyList<ModelDescriptor> Models => [];
        public List<string> SecondCallMessages { get; } = [];

        public IChatClient CreateChatClient(ModelBinding binding) => new Client(SecondCallMessages);

        private sealed class Client(List<string> secondCallMessages) : IChatClient
        {
            private int _calls;

            public void Dispose() { }
            public object? GetService(Type serviceType, object? serviceKey = null) => null;

            public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            {
                if (Interlocked.Increment(ref _calls) == 1)
                {
                    return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "wait_step")])));
                }

                foreach (var message in messages)
                {
                    secondCallMessages.Add(message.Text ?? string.Empty);
                }

                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "cross-node-ok")));
            }

            public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                await Task.CompletedTask.ConfigureAwait(false);

                if (Interlocked.Increment(ref _calls) == 1)
                {
                    yield return new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("c1", "wait_step")]);
                    yield break;
                }

                foreach (var message in messages)
                {
                    secondCallMessages.Add(message.Text ?? string.Empty);
                }

                yield return new ChatResponseUpdate(ChatRole.Assistant, "cross-node-ok");
            }
        }
    }
}
