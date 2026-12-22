using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Compilation;

/// <summary>
/// The harness modes a definition names: the rules the validator and the compiler share, and what reaches the
/// framework's mode provider.
/// </summary>
public sealed class AgentModeValidationTests
{
    private static readonly AgentModeSettings Review = new() { Name = "review", Instructions = "Only point out problems." };
    private static readonly AgentModeSettings Write = new() { Name = "write", Instructions = "Rewrite the text." };

    [Fact]
    public async Task The_model_sees_the_definitions_modes_and_starts_in_the_default_mode()
    {
        var client = new FakeChatClient();
        var compiler = new AgentDefinitionCompiler(TestData.Providers(new FakeModelProvider(client)), TestData.Registry());
        var definition = Definition(new HarnessSettings { Modes = [Review, Write], DefaultMode = "write", DisableTodoProvider = true });

        DefinitionOptionRules.FindProblems(definition).ShouldBeEmpty();
        var agent = compiler.Compile(definition);
        var session = await agent.CreateSessionAsync(TestContext.Current.CancellationToken);
        await agent.RunAsync("hello", session, cancellationToken: TestContext.Current.CancellationToken);

        var options = client.LastOptions.ShouldNotBeNull();
        var instructions = string.Join('\n', new[] { options.Instructions }
            .Concat(client.LastRequest.Where(static message => message.Role == ChatRole.System).Select(static message => message.Text)));

        instructions.ShouldContain("Only point out problems.");
        instructions.ShouldContain("Rewrite the text.");
        instructions.ShouldContain("You are currently operating in the write mode.");
        instructions.ShouldNotContain("#### plan");
        options.Tools!.Select(static tool => tool.Name).ShouldContain("mode_get", StringComparer.Ordinal);
    }

    [Fact]
    public void A_definition_without_modes_keeps_the_frameworks_modes()
    {
        var definition = Definition(new HarnessSettings());

        DefinitionOptionRules.FindProblems(definition).ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(InvalidModes))]
    public void A_mode_list_the_definition_cannot_use_is_a_problem_and_stops_compilation(
        string scenario,
        HarnessSettings harness,
        string code,
        string path)
    {
        var definition = Definition(harness);

        var problem = DefinitionOptionRules.FindProblems(definition).ShouldHaveSingleItem(scenario);

        problem.Code.ShouldBe(code, scenario);
        problem.Path.ShouldBe(path, scenario);

        var compiler = new AgentDefinitionCompiler(TestData.Providers(new FakeModelProvider()), TestData.Registry());
        Should.Throw<TraconCompilationException>(() => compiler.Compile(definition)).Message.ShouldContain(problem.Message);
    }

    public static TheoryData<string, HarnessSettings, string, string> InvalidModes()
        => new()
        {
            { "no mode", new HarnessSettings { Modes = [] }, "invalid_agent_mode", "harness.modes" },
            {
                "17 modes",
                new HarnessSettings { Modes = [.. Enumerable.Range(0, 17).Select(static i => new AgentModeSettings { Name = $"m{i}", Instructions = "x" })] },
                "invalid_agent_mode",
                "harness.modes"
            },
            {
                "names that differ in case",
                new HarnessSettings { Modes = [Review, new AgentModeSettings { Name = "REVIEW", Instructions = "x" }] },
                "invalid_agent_mode",
                "harness.modes[1].name"
            },
            {
                "a name with a space",
                new HarnessSettings { Modes = [new AgentModeSettings { Name = "two words", Instructions = "x" }] },
                "invalid_agent_mode",
                "harness.modes[0].name"
            },
            {
                "blank instructions",
                new HarnessSettings { Modes = [new AgentModeSettings { Name = "quiet", Instructions = "  " }] },
                "invalid_agent_mode",
                "harness.modes[0].instructions"
            },
            { "an unknown default", new HarnessSettings { Modes = [Review], DefaultMode = "write" }, "invalid_agent_mode", "harness.defaultMode" },
            { "a default in another case", new HarnessSettings { Modes = [Review], DefaultMode = "Review" }, "invalid_agent_mode", "harness.defaultMode" },
            { "a default without modes", new HarnessSettings { DefaultMode = "execute" }, "invalid_agent_mode", "harness.defaultMode" },
            {
                "modes with the provider off",
                new HarnessSettings { Modes = [Review], DisableAgentModeProvider = true },
                "agent_modes_without_mode_provider",
                "harness.modes"
            },
        };

    [Fact]
    public void Sixteen_modes_are_allowed()
    {
        var definition = Definition(new HarnessSettings
        {
            Modes = [.. Enumerable.Range(0, 16).Select(static i => new AgentModeSettings { Name = $"m{i}", Instructions = "x" })],
        });

        DefinitionOptionRules.FindProblems(definition).ShouldBeEmpty();
    }

    private static AgentDefinition Definition(HarnessSettings harness) => TestData.Definition(harness: harness);
}
