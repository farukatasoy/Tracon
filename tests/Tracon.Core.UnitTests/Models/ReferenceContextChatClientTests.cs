using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Tracon.Core.UnitTests.Models;

/// <summary>Where the reference material stands in a model request, and that the caller's request stays as it was.</summary>
public sealed class ReferenceContextChatClientTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task It_stands_before_the_latest_question_in_a_copy_of_the_request(bool streaming)
    {
        ChatMessage[] messages = [new(ChatRole.User, "earlier"), new(ChatRole.Assistant, "answer"), new(ChatRole.User, "now")];

        var sent = await SendAsync(messages, streaming);

        sent.Select(static message => message.Text).ShouldBe(["earlier", "answer", "resource", "now"]);
        sent[2].GetAgentRequestMessageSourceType().ShouldBe(AgentRequestMessageSourceType.AIContextProvider);
        sent[2].GetAgentRequestMessageSourceId().ShouldBe("source");
        messages.Length.ShouldBe(3);

        // Every call composes its own copy, so a second call of the loop carries it once as well.
        (await SendAsync(messages, streaming)).Count.ShouldBe(4);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task It_does_not_separate_a_tool_call_from_its_answer(bool approval)
    {
        var call = new FunctionCallContent("call-1", "lookup");
        ChatMessage answer = approval
            ? new(ChatRole.User, [new ToolApprovalRequestContent("request-1", call).CreateResponse(true)])
            : new(ChatRole.Tool, [new FunctionResultContent("call-1", "found")]);
        ChatMessage[] messages = [new(ChatRole.User, "question"), new(ChatRole.Assistant, [call]), answer];

        var sent = await SendAsync(messages, streaming: false);

        sent[0].Text.ShouldBe("resource");
        sent.Skip(1).ShouldBe(messages);
    }

    [Fact]
    public async Task Without_a_question_it_goes_last()
    {
        var retrieved = new ChatMessage(ChatRole.User, "retrieved")
            .WithAgentRequestMessageSource(AgentRequestMessageSourceType.AIContextProvider, "search");

        var sent = await SendAsync([new(ChatRole.Assistant, "answer"), retrieved], streaming: false);

        sent.Select(static message => message.Text).ShouldBe(["answer", "retrieved", "resource"]);
    }

    [Fact]
    public async Task When_nothing_can_be_read_the_request_goes_as_it_is()
    {
        ChatMessage[] messages = [new(ChatRole.User, "now")];
        var inner = new CapturingClient();
        using var client = new ReferenceContextChatClient(
            static _ => new ValueTask<ChatMessage?>((ChatMessage?)null), "source", inner);

        await client.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        inner.Sent.ShouldNotBeNull().ShouldBe(messages);
    }

    /// <summary>A registry of the host's own builds the client; the ring goes above it.</summary>
    [Fact]
    public async Task A_client_the_hosts_registry_built_gets_the_material_too()
    {
        var inner = new CapturingClient();
        var rings = ChatClientRings.Empty.WithRequestContext(static client => new ReferenceContextChatClient(
            static _ => new ValueTask<ChatMessage?>(new ChatMessage(ChatRole.User, "resource")), "source", client));

        using var client = PendingChatClient.Built(inner).Build(rings);
        await client.GetResponseAsync([new(ChatRole.User, "now")], cancellationToken: TestContext.Current.CancellationToken);

        inner.Sent.ShouldNotBeNull().Select(static message => message.Text).ShouldBe(["resource", "now"]);
    }

    private static async Task<List<ChatMessage>> SendAsync(IReadOnlyList<ChatMessage> messages, bool streaming)
    {
        var inner = new CapturingClient();
        using var client = new ReferenceContextChatClient(
            static _ => new ValueTask<ChatMessage?>(new ChatMessage(ChatRole.User, "resource")), "source", inner);

        if (streaming)
        {
            await foreach (var _ in client.GetStreamingResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken))
            {
            }
        }
        else
        {
            await client.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);
        }

        return [.. inner.Sent!];
    }

    private sealed class CapturingClient : IChatClient
    {
        public IReadOnlyList<ChatMessage>? Sent { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Sent = [.. messages];

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Sent = [.. messages];
            await Task.Yield();

            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
