using System.Net;
using System.Runtime.CompilerServices;
using AGUI.Abstractions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AGUI.FunctionalTests.Infrastructure;
using Tracon.Testing;

namespace Tracon.AGUI.FunctionalTests;

/// <summary>
/// <c>end_conversation</c> on a host with no voice layer: a written chat agent lists the tool, the front end sees the call
/// and its result in the stream, and the rule about the goodbye is the one a voice conversation follows.
/// </summary>
public sealed class EndConversationToolWithoutVoiceTests
{
    private const string Agent = "written-tutor";
    private const string Tool = "end_conversation";

    [Fact]
    public async Task A_goodbye_and_the_call_in_one_answer_end_the_run_with_one_model_request()
    {
        var model = new GoodbyeModel("goodbye-model", "Goodbye, see you next lesson.");

        await using var host = await AGUITestHost.StartAsync(builder => builder
            .AddEndConversationTool()
            .AddModelProvider(model)
            .AddAgent(TestAgents.Definition(Agent, "goodbye-model", Tool)));

        var response = await host.RunAsync(Agent, AGUIInputs.User("t-end-1", "thanks, that's all", "r1"));

        response.Status.ShouldBe(HttpStatusCode.OK, response.Body);
        model.Requests.ShouldBe(1, "the goodbye was said before the call, so the model is not asked again");

        var start = response.Events.OfType<ToolCallStartEvent>().ShouldHaveSingleItem();

        start.ToolCallName.ShouldBe(Tool);
        response.Events.OfType<ToolCallResultEvent>().ShouldHaveSingleItem().ToolCallId.ShouldBe(start.ToolCallId);
        string.Concat(response.Events.OfType<TextMessageContentEvent>().Select(static content => content.Delta))
            .ShouldBe("Goodbye, see you next lesson.");
        response.Events.OfType<RunFinishedEvent>().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_call_with_no_goodbye_asks_the_model_for_one()
    {
        var model = new FakeModelProvider("silent-model").CallsTool(Tool).RespondsWith("Goodbye, take care.");

        await using var host = await AGUITestHost.StartAsync(builder => builder
            .AddEndConversationTool()
            .AddModelProvider(model)
            .AddAgent(TestAgents.Definition(Agent, "silent-model", Tool)));

        var response = await host.RunAsync(Agent, AGUIInputs.User("t-end-2", "bye", "r1"));

        response.Status.ShouldBe(HttpStatusCode.OK, response.Body);
        response.Events.OfType<ToolCallStartEvent>().ShouldHaveSingleItem().ToolCallName.ShouldBe(Tool);
        response.Events.OfType<ToolCallResultEvent>().ShouldHaveSingleItem();
        response.Body.ShouldContain("Say a short goodbye now", Case.Sensitive, "the tool's result asks the model for the goodbye");
        response.Body.ShouldContain("Goodbye, take care.");
    }

    [Fact]
    public async Task A_host_that_does_not_ask_for_the_tool_does_not_get_it()
    {
        // The tool is opt-in: a host that names a tool of its own end_conversation keeps it.
        await using var host = await AGUITestHost.StartAsync();

        host.Services.GetRequiredService<IToolRegistry>().List().ShouldNotContain(static tool => string.Equals(tool.Name, Tool, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_tool_and_the_voice_layer_together_register_the_tool_once_in_either_order(bool toolFirst)
    {
        await using var host = await AGUITestHost.StartAsync(builder =>
        {
            if (toolFirst)
            {
                builder.AddEndConversationTool().UseVoiceConversation().AddEndConversationTool();
            }
            else
            {
                builder.UseVoiceConversation().AddEndConversationTool().UseVoiceConversation();
            }
        });

        host.Services.GetRequiredService<IToolRegistry>().List().Count(static tool => string.Equals(tool.Name, Tool, StringComparison.Ordinal)).ShouldBe(1);
    }

    /// <summary>A model whose first answer says a goodbye and calls <c>end_conversation</c> in one streamed response.</summary>
    private sealed class GoodbyeModel(string name, string goodbye) : IModelProvider
    {
        private int _requests;

        public string Name { get; } = name;

        public IReadOnlyList<ModelDescriptor> Models { get; } = [new ModelDescriptor { Name = name + "-1" }];

        public int Requests => Volatile.Read(ref _requests);

        public IChatClient CreateChatClient(ModelBinding binding) => new Client(this);

        private List<ChatResponseUpdate> Next()
        {
            var first = Interlocked.Increment(ref _requests) == 1;

            if (!first)
            {
                return [new ChatResponseUpdate(ChatRole.Assistant, "Still here.") { MessageId = "late" }];
            }

            var cut = goodbye.Length / 2;

            return
            [
                new ChatResponseUpdate(ChatRole.Assistant, goodbye[..cut]) { MessageId = "words" },
                new ChatResponseUpdate(ChatRole.Assistant, goodbye[cut..]) { MessageId = "words" },
                new ChatResponseUpdate(
                    ChatRole.Assistant,
                    [new FunctionCallContent("end-1", Tool, new Dictionary<string, object?>(StringComparer.Ordinal))])
                {
                    MessageId = "words",
                },
            ];
        }

        private sealed class Client(GoodbyeModel owner) : IChatClient
        {
            public Task<ChatResponse> GetResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                CancellationToken cancellationToken = default)
                => Task.FromResult(owner.Next().ToChatResponse());

            public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                foreach (var update in owner.Next())
                {
                    await Task.Yield();

                    yield return update;
                }
            }

            public object? GetService(Type serviceType, object? serviceKey = null) => null;

            public void Dispose()
            {
                // Nothing to release.
            }
        }
    }
}
