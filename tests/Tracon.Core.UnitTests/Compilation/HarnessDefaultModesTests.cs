using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Compilation;

/// <summary>
/// What Microsoft Agent Framework does with agent mode names: the names it gives a harness agent that
/// declares none, and how it compares a mode name with them.
/// </summary>
/// <remarks>
/// The check of a loop criterion's <c>modes</c> repeats both facts. A framework update that changes either one
/// must turn this file red, or the check would refuse a name that works or accept one that never matches.
/// </remarks>
// MAAI001: the harness providers and the loop evaluators are marked "evaluation purposes only"
#pragma warning disable MAAI001
public sealed class HarnessDefaultModesTests
{
    [Fact]
    public async Task The_framework_gives_an_agent_without_modes_the_modes_plan_and_execute()
    {
        var (agent, session) = await AgentAsync();
        using var provider = new AgentModeProvider(new AgentModeProviderOptions());

        var context = await provider.InvokingAsync(
            new AIContextProvider.InvokingContext(agent, session, new AIContext()),
            TestContext.Current.CancellationToken);

        var modeSet = context.Tools.ShouldNotBeNull().Single(static tool => string.Equals(tool.Name, "mode_set", StringComparison.Ordinal));
        modeSet.Description.ShouldEndWith("Supported modes: \"plan\", \"execute\".", Case.Sensitive);
        (await provider.GetModeAsync(session, TestContext.Current.CancellationToken)).ShouldBe("plan");
    }

    [Fact]
    public async Task The_framework_matches_a_mode_name_by_exact_case()
    {
        var (_, session) = await AgentAsync();
        using var provider = new AgentModeProvider(new AgentModeProviderOptions());

        await Should.ThrowAsync<ArgumentException>(async () =>
            await provider.SetModeAsync(session, "Execute", TestContext.Current.CancellationToken));

        await provider.SetModeAsync(session, "execute", TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("plan", true)]
    [InlineData("Plan", false)]
    public async Task The_frameworks_todo_criterion_matches_its_modes_by_exact_case(string mode, bool continues)
    {
        var todos = new TodoProvider();
        using var modes = new AgentModeProvider(new AgentModeProviderOptions());
        var agent = new ChatClientAgent(new FakeChatClient(), new ChatClientAgentOptions { AIContextProviders = [todos, modes] });
        var session = await agent.CreateSessionAsync(TestContext.Current.CancellationToken);
        await AddTodoAsync(todos, agent, session);

        var evaluator = new TodoCompletionLoopEvaluator(new TodoCompletionLoopEvaluatorOptions { Modes = [mode] });
        var evaluation = await evaluator.EvaluateAsync(
            new LoopContext(agent, session, [], new AgentResponse()),
            TestContext.Current.CancellationToken);

        // The session is in the default mode "plan" and has one open todo item.
        evaluation.ShouldReinvoke.ShouldBe(continues);
    }

    private static async Task<(AIAgent Agent, AgentSession Session)> AgentAsync()
    {
        var agent = new ChatClientAgent(new FakeChatClient());

        return (agent, await agent.CreateSessionAsync(TestContext.Current.CancellationToken));
    }

    private static async Task AddTodoAsync(TodoProvider todos, AIAgent agent, AgentSession session)
    {
        var context = await todos.InvokingAsync(
            new AIContextProvider.InvokingContext(agent, session, new AIContext()),
            TestContext.Current.CancellationToken);
        var add = (AIFunction)context.Tools.ShouldNotBeNull().Single(static tool => string.Equals(tool.Name, "todos_add", StringComparison.Ordinal));

        await add.InvokeAsync(
            new AIFunctionArguments(StringComparer.Ordinal) { ["todos"] = JsonSerializer.SerializeToElement(new[] { new { title = "open item" } }) },
            TestContext.Current.CancellationToken);
        (await todos.GetRemainingTodosAsync(session, TestContext.Current.CancellationToken)).Count.ShouldBe(1);
    }
}
#pragma warning restore MAAI001
