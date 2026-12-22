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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_compile_transform_wraps_the_search_the_model_calls(bool replaced)
    {
        // A continuation hands the compiler a player that answers a recorded call. It has to sit on the tool the model
        // calls: the provider holding the transform proves nothing if the offered tool does not go through it.
        var files = new CountingFileStore();
        await files.WriteAsync("default/test-agent/invoice.txt", "Invoice FILE-7841 was paid on Monday.", TestContext.Current.CancellationToken);
        Func<AIFunction, AIFunction>? transform = replaced ? static function => new RecordedAnswer(function) : null;
        var (client, results) = Searching("invoice FILE-7841");

        var agent = Compiler(TestData.Registry(), client, files)
            .Compile(Definition(TextSearchTime.OnDemand, []), ResolvedCallableAgents.Empty, transform);
        await agent.RunAsync("was invoice FILE-7841 paid?", cancellationToken: TestContext.Current.CancellationToken);

        var result = results().ShouldHaveSingleItem();
        files.Searches.ShouldBe(replaced ? 0 : 1);
        result.ShouldContain(replaced ? RecordedAnswer.Text : "Invoice FILE-7841 was paid on Monday.");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\n\t")]
    public async Task An_on_demand_search_for_nothing_is_refused_and_does_not_return_the_files(string query)
    {
        // An empty pattern matches every line, so a search for nothing would hand the model every file it has.
        var files = new CountingFileStore();
        await files.WriteAsync("default/test-agent/invoice.txt", "Invoice FILE-7841 was paid on Monday.\nThe office is closed  on 1 May.", TestContext.Current.CancellationToken);
        var (client, results) = Searching(query);

        var agent = Compiler(TestData.Registry(), client, files).Compile(Definition(TextSearchTime.OnDemand, []));
        await agent.RunAsync("search", cancellationToken: TestContext.Current.CancellationToken);

        var result = results().ShouldHaveSingleItem();
        result.ShouldNotContain("FILE-7841");
        result.ShouldNotContain("office");
        result.ShouldContain("no words to search for");
        files.Searches.ShouldBe(0);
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

    // A model that calls the search once with the given query and then answers; the second value reads what the
    // search returned to it.
    private static (FakeChatClient Client, Func<IReadOnlyList<string>> Results) Searching(string query)
    {
        var calls = 0;
        var client = new FakeChatClient(_ => ++calls == 1
            ? new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(
                "call-1",
                GovernedTextSearchProvider.SearchToolName,
                new Dictionary<string, object?>(StringComparer.Ordinal) { ["userQuestion"] = query })]))
            : new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")));

        return (client, () => [.. client.LastRequest
            .SelectMany(static message => message.Contents)
            .OfType<FunctionResultContent>()
            .Select(static content => content.Result?.ToString() ?? string.Empty)]);
    }

    private static AgentDefinitionCompiler Compiler(IToolRegistry registry, IChatClient? client = null, AgentFileStore? files = null)
        => new(
            TestData.Providers(new FakeModelProvider(client)),
            registry,
            new AgentCompilationServices
            {
                FileStore = files ?? new InMemoryAgentFileStore(),
                TenantContext = new FixedTenantContext("default"),
                Provider = new ServiceCollection().AddSingleton(BuiltInToolGovernanceTestSupport.Create()).BuildServiceProvider(),
            });

    private sealed class RecordedAnswer(AIFunction inner) : DelegatingAIFunction(inner)
    {
        public const string Text = "the recorded answer";

        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
            => new(Text);
    }

    private sealed class CountingFileStore : AgentFileStore
    {
        private readonly InMemoryAgentFileStore _inner = new();

        public int Searches { get; private set; }

        public override Task<IReadOnlyList<FileSearchResult>> SearchAsync(
            string directory,
            string regexPattern,
            string? globPattern = null,
            bool recursive = false,
            CancellationToken cancellationToken = default)
        {
            Searches++;

            return _inner.SearchAsync(directory, regexPattern, globPattern, recursive, cancellationToken);
        }

        public override Task WriteAsync(string path, string content, CancellationToken cancellationToken = default)
            => _inner.WriteAsync(path, content, cancellationToken);

        public override Task<string?> ReadAsync(string path, CancellationToken cancellationToken = default)
            => _inner.ReadAsync(path, cancellationToken);

        public override Task<bool> DeleteAsync(string path, CancellationToken cancellationToken = default)
            => _inner.DeleteAsync(path, cancellationToken);

        public override Task<bool> FileExistsAsync(string path, CancellationToken cancellationToken = default)
            => _inner.FileExistsAsync(path, cancellationToken);

        public override Task<IReadOnlyList<FileStoreEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default)
            => _inner.ListChildrenAsync(directory, cancellationToken);

        public override Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default)
            => _inner.CreateDirectoryAsync(path, cancellationToken);
    }
}
