using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

// MAAI001: ChatHistoryProvider.InvokedContext is marked "evaluation purposes only". It is the one public way to write
// the history of a session without running an agent, and the product writes through it the same way.
#pragma warning disable MAAI001

namespace Tracon.Tests.Common;

/// <summary>
/// The SQL history keeps nothing of a turn whose answer asks for input Tracon cannot carry, written once for every SQL
/// provider.
/// </summary>
/// <remarks>
/// An agent built on a client Tracon did not build hands such an answer to the history provider before the run recording
/// refuses it; the provider writes neither the answer nor the question that led to it.
/// </remarks>
public abstract class RefusedTurnHistoryContract
{
    /// <summary>Opens the store context of one migrated, empty schema.</summary>
    /// <returns>The context.</returns>
    internal abstract ValueTask<SqlStoreContext> OpenAsync();

    /// <summary>A refused turn adds no row; the turn before it stays.</summary>
    /// <returns>A task that completes when the checks are done.</returns>
    [Fact]
    public async Task A_turn_that_asks_for_input_Tracon_cannot_carry_writes_no_row()
    {
        var context = await OpenAsync();
        var history = new SqlChatHistoryProvider(context, new FixedTenant());
        var agent = new ChatClientAgent(new UnusedChatClient(), name: "support");
        var session = await agent.CreateSessionAsync(TestContext.Current.CancellationToken);

        await StoreAsync(history, agent, session, "where is my order", [new TextContent("it ships today")]);
        await StoreAsync(history, agent, session, "and the survey?", [new TextContent("one question"), new SurveyRequestContent("survey-1")]);

        var items = await context.ExecuteStatementAsync(
            $"SELECT COUNT(*) FROM {context.Dialect.QualifyTable("conversation_items")}",
            static _ => { },
            static async (command, token) => Convert.ToInt64(await DbHelpers.ExecuteScalarAsync(command, token), System.Globalization.CultureInfo.InvariantCulture),
            TestContext.Current.CancellationToken);

        items.ShouldBe(2, "the question and the answer of the first turn only");
    }

    private static async ValueTask StoreAsync(
        SqlChatHistoryProvider history,
        AIAgent agent,
        AgentSession session,
        string question,
        IList<AIContent> answer)
        => await history.InvokedAsync(
            new ChatHistoryProvider.InvokedContext(
                agent,
                session,
                [new ChatMessage(ChatRole.User, question)],
                [new ChatMessage(ChatRole.Assistant, answer)]),
            TestContext.Current.CancellationToken);

    private sealed class SurveyRequestContent(string requestId) : InputRequestContent(requestId);

    private sealed class FixedTenant : ITenantContext
    {
        public string TenantId => "tenant-a";
    }

    private sealed class UnusedChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("The history is written without a model call.");

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("The history is written without a model call.");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
            // Nothing to release.
        }
    }
}
