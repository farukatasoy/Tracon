using System.Net;
using System.Runtime.CompilerServices;
using AGUI.Abstractions;
using Microsoft.Extensions.AI;
using Tracon.AGUI.FunctionalTests.Infrastructure;

namespace Tracon.AGUI.FunctionalTests;

/// <summary>
/// A run whose model asks for input Tracon cannot carry ends in <c>RUN_ERROR</c>, never in an interrupt: a front end
/// has no answer to give, and an interrupt would ask it for one.
/// </summary>
public sealed class AGUIUnsupportedInputRequestTests
{
    private const string AgentName = "survey-agent";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_stream_ends_with_RUN_ERROR_and_no_interrupt(bool nextToAnApproval)
    {
        AIContent[] contents = nextToAnApproval
            ? [new FunctionCallContent("call-1", "refund_order", new Dictionary<string, object?>(StringComparer.Ordinal)), new SurveyRequestContent("survey-1")]
            : [new SurveyRequestContent("survey-1")];

        await using var host = await AGUITestHost.StartAsync(builder => builder
            .AddTool(
                (Func<string>)(static () => "refunded"),
                name: "refund_order",
                description: "Refunds an order.",
                configure: static options => options.RequiresApproval = true)
            .AddModelProvider(new SurveyModelProvider(contents))
            .AddAgent(TestAgents.Definition(AgentName, "survey-model", "refund_order")));

        var response = await host.RunAsync(AgentName, AGUIInputs.User("t-survey", "hello"));

        response.Status.ShouldBe(HttpStatusCode.OK, response.Body);

        var error = response.Events.OfType<RunErrorEvent>().ShouldHaveSingleItem();

        error.Code.ShouldBe(TraconInputRequestException.InputRequestUnsupportedErrorType);
        response.Types.ShouldNotContain("RUN_FINISHED", StringComparer.Ordinal, "a failed run neither finishes nor interrupts");

        var run = await host.Services.GetRequiredService<IRunStore>()
            .QueryRunsAsync(new RunQuery { SessionId = "t-survey" }, TestContext.Current.CancellationToken);

        var record = run.ShouldHaveSingleItem();

        record.Status.ShouldBe(RunStatus.Failed);
        record.Error.ShouldNotBeNull().Class.ShouldBe(RunErrorClass.InputRequestUnsupported);
    }

    private sealed class SurveyRequestContent(string requestId) : InputRequestContent(requestId);

    private sealed class SurveyModelProvider(IReadOnlyList<AIContent> contents) : IModelProvider
    {
        public string Name => "survey-model";

        public IReadOnlyList<ModelDescriptor> Models { get; } = [new ModelDescriptor { Name = "survey-model-1" }];

        public IChatClient CreateChatClient(ModelBinding binding) => new Client(contents);

        private sealed class Client(IReadOnlyList<AIContent> contents) : IChatClient
        {
            public Task<ChatResponse> GetResponseAsync(
                IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
                => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [.. contents])));

            public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<ChatMessage> messages,
                ChatOptions? options = null,
                [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                foreach (var content in contents)
                {
                    await Task.Yield();
                    yield return new ChatResponseUpdate(ChatRole.Assistant, [content]);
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
