using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Compilation;

/// <summary>
/// The skill instruction a definition sets: it must hold the placeholder the framework requires, it reaches the
/// model with the skill list in it, and it changes no approval.
/// </summary>
public sealed class SkillSettingsValidationTests
{
    private const string SkillName = "tone";

    [Theory]
    [InlineData("Skills you may use: nothing.")]
    [InlineData("Skills: {SKILLS}")]
    [InlineData("")]
    public void An_instruction_without_the_placeholder_is_a_problem_and_stops_compilation(string prompt)
    {
        var definition = TestData.Definition() with
        {
            SkillNames = [SkillName],
            Skills = new SkillSettings { InstructionPrompt = prompt },
        };

        var problem = DefinitionOptionRules.FindProblems(definition).ShouldHaveSingleItem();

        problem.Code.ShouldBe("invalid_skill_instruction_prompt");
        problem.Path.ShouldBe("skills.instructionPrompt");
        Should.Throw<TraconCompilationException>(() => Compiler(new FakeChatClient(), new InMemoryAgentSkillStore()).Compile(definition));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_instruction_reaches_the_model_with_the_skill_list_and_the_script_tool_still_asks(bool harness)
    {
        var store = new InMemoryAgentSkillStore();
        await store.SaveAsync(new AgentSkillDefinition
        {
            TenantId = "default",
            Name = SkillName,
            Description = "Tone of the replies.",
            Instructions = "Follow the tone.",
        });
        var client = new FakeChatClient();
        var definition = TestData.Definition(harness: harness ? new HarnessSettings() : null) with
        {
            SkillNames = [SkillName],
            Skills = new SkillSettings { InstructionPrompt = "HOUSE SKILLS:\n{skills}\nEND", DisableReadApproval = true },
        };

        DefinitionOptionRules.FindProblems(definition).ShouldBeEmpty();
        var agent = Compiler(client, store).Compile(definition);
        var session = await agent.CreateSessionAsync(TestContext.Current.CancellationToken);
        await agent.RunAsync("Hello.", session, cancellationToken: TestContext.Current.CancellationToken);

        var options = client.LastOptions.ShouldNotBeNull();
        var instructions = string.Join('\n', new[] { options.Instructions }
            .Concat(client.LastRequest.Where(static message => message.Role == ChatRole.System).Select(static message => message.Text)));

        instructions.ShouldContain("HOUSE SKILLS:");
        instructions.ShouldContain(SkillName);
        instructions.ShouldNotContain("You have access to skills containing domain-specific knowledge");

        var script = options.Tools!.Single(static tool => string.Equals(tool.Name, "run_skill_script", StringComparison.Ordinal));
        script.GetService<ApprovalRequiredAIFunction>().ShouldNotBeNull("no setting turns the script approval off");
    }

    private static AgentDefinitionCompiler Compiler(FakeChatClient client, InMemoryAgentSkillStore store)
    {
        var options = Options.Create(new TraconOptions());

        return new AgentDefinitionCompiler(
            TestData.Providers(new FakeModelProvider(client)),
            TestData.Registry(),
            new AgentCompilationServices
            {
                Skills = new AgentSkillCatalog([], store, new SingleTenantContext(options), options),
            });
    }
}
