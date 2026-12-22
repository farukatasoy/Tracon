using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.Core.UnitTests.Fakes;
using Tracon.Core.UnitTests.Tools;

// MAAI001: the file store types are "evaluation purposes only" - the same rationale as the compiler.
#pragma warning disable MAAI001

namespace Tracon.Core.UnitTests.Compilation;

/// <summary>
/// What an agent with an on-demand file text search compiles to, what it refuses, and what a continuation
/// knows about its search.
/// </summary>
public sealed class TextSearchOnDemandCompileTests
{
    [Fact]
    public async Task The_wrapper_keeps_the_state_key_of_the_frameworks_provider()
    {
        var provider = new GovernedTextSearchProvider(
            static (_, _) => Task.FromResult<IEnumerable<TextSearchProvider.TextSearchResult>>([]),
            citationsPrompt: null,
            BuiltInToolGovernanceTestSupport.Create(),
            loggerFactory: null);
        var client = new FakeChatClient();
        var agent = client.AsAIAgent(new ChatClientAgentOptions { AIContextProviders = [provider] });

        await agent.RunAsync("hi", cancellationToken: TestContext.Current.CancellationToken);

        provider.StateKeys.ShouldBe(["TextSearchProvider"]);
        client.LastOptions!.Tools!.Select(static tool => tool.Name).ShouldBe([GovernedTextSearchProvider.SearchToolName]);
    }

    [Fact]
    public void A_tool_with_the_search_tools_name_stops_compilation_only_on_demand()
    {
        var registry = TestData.Registry(TestData.Tool("search_files"));

        Should.Throw<TraconCompilationException>(() => Compiler(registry).Compile(Definition(TextSearchTime.OnDemand, ["search_files"])))
            .Message.ShouldContain("'search_files'");

        Compiler(registry).Compile(Definition(TextSearchTime.BeforeEachTurn, ["search_files"])).ShouldNotBeNull();
    }

    [Fact]
    public void Without_the_tool_chain_an_on_demand_search_does_not_compile()
    {
        var compiler = new AgentDefinitionCompiler(
            TestData.Providers(new FakeModelProvider()),
            TestData.Registry(),
            new AgentCompilationServices
            {
                FileStore = new InMemoryAgentFileStore(),
                TenantContext = new FixedTenantContext("default"),
            });

        Should.Throw<TraconCompilationException>(() => compiler.Compile(Definition(TextSearchTime.OnDemand, [])))
            .Message.ShouldContain("on-demand text search");
        compiler.Compile(Definition(TextSearchTime.BeforeEachTurn, [])).ShouldNotBeNull();
    }

    [Theory]
    [InlineData(TextSearchTime.OnDemand, null)]
    [InlineData(TextSearchTime.BeforeEachTurn, "cite your files")]
    public void Search_settings_without_the_text_search_are_a_problem_and_stop_compilation(TextSearchTime time, string? citations)
    {
        var definition = TestData.Definition() with
        {
            Memory = new MemorySettings { TextSearchTime = time, TextSearchCitationsPrompt = citations },
        };

        var problem = DefinitionOptionRules.FindProblems(definition).ShouldHaveSingleItem();

        problem.Code.ShouldBe("text_search_settings_without_text_search");
        problem.Path.ShouldBe(citations is null ? "memory.textSearchTime" : "memory.textSearchCitationsPrompt");
        Should.Throw<TraconCompilationException>(() => Compiler(TestData.Registry()).Compile(definition));
    }

    [Fact]
    public void A_continuation_may_run_the_file_search_again()
    {
        // The search only reads, and it is not in the tool registry: without this a run that searched and was
        // interrupted would be refused an automatic continuation.
        BuiltInToolGovernance.IsRepeatableRead(GovernedTextSearchProvider.SearchToolName).ShouldBeTrue();
    }

    private static AgentDefinition Definition(TextSearchTime time, IReadOnlyList<string> toolNames)
        => TestData.Definition(toolNames: toolNames) with
        {
            Memory = new MemorySettings { EnableTextSearch = true, TextSearchTime = time },
        };

    private static AgentDefinitionCompiler Compiler(IToolRegistry registry)
        => new(
            TestData.Providers(new FakeModelProvider()),
            registry,
            new AgentCompilationServices
            {
                FileStore = new InMemoryAgentFileStore(),
                TenantContext = new FixedTenantContext("default"),
                Provider = new ServiceCollection().AddSingleton(BuiltInToolGovernanceTestSupport.Create()).BuildServiceProvider(),
            });
}
