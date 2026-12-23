using System.Collections.Concurrent;
using Microsoft.Agents.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Compilation;

/// <summary>
/// A <c>todoCompletion</c> criterion reads the agent's todo provider, its modes the mode provider, and a
/// <c>backgroundTaskCompletion</c> criterion the background agents provider. Without the provider the framework's criterion
/// throws on every iteration and the loop stops after its first answer, so the save is refused; a definition that is already
/// stored compiles with a warning. An agent extension may bring the provider, and the built agent decides then.
/// </summary>
// MAAI001: the harness options and the providers an extension adds are marked "evaluation purposes only"
#pragma warning disable MAAI001
public sealed class LoopCriterionProviderTests
{
    private const string Unavailable = "loop_criterion_unavailable";
    private const string ModeUnknown = "loop_criterion_mode_unknown";
    private const string Todo = "todoCompletion";
    private const string Background = "backgroundTaskCompletion";

    public static TheoryData<string, AgentDefinition, string> Unworkable()
        => new()
        {
            { "todo provider off", Definition(new HarnessSettings { DisableTodoProvider = true }, Todo), nameof(HarnessSettings.DisableTodoProvider) },
            { "todo in another casing", Definition(new HarnessSettings { DisableTodoProvider = true }, "TODOCOMPLETION"), nameof(HarnessSettings.DisableTodoProvider) },
            { "no callable agent", Definition(new HarnessSettings(), Background), "callable agent" },
            {
                "callable agents in Tool mode",
                Definition(new HarnessSettings(), Background) with
                {
                    CallableAgents = ["helper"],
                    SubAgents = new SubAgentSettings { CallMode = SubAgentCallMode.Tool },
                },
                nameof(SubAgentCallMode.Tool)
            },
        };

    [Theory]
    [MemberData(nameof(Unworkable))]
    public async Task A_criterion_whose_provider_the_agent_cannot_have_is_refused(string scenario, AgentDefinition definition, string named)
    {
        var report = await ValidateAsync(definition);

        report.Valid.ShouldBeFalse(scenario);
        var finding = Findings(report, Unavailable).ShouldHaveSingleItem(scenario);
        finding.Severity.ShouldBe(ValidationSeverity.Error, scenario);
        finding.Path.ShouldBe("harness.loop.criteria[0].kind", scenario);
        finding.Message.ShouldContain(named, Case.Sensitive, scenario);
    }

    [Theory]
    [MemberData(nameof(Unworkable))]
    public async Task A_definition_that_already_carries_such_a_criterion_compiles_and_warns(string scenario, AgentDefinition definition, string named)
    {
        var log = new RecordingLoggers();

        _ = await CompileAsync(log, definition);

        var warning = log.Warnings.ShouldHaveSingleItem(scenario);
        warning.ShouldContain(definition.Name, Case.Sensitive);
        warning.ShouldContain(Unavailable, Case.Sensitive);
        warning.ShouldContain("harness.loop.criteria[0].kind", Case.Sensitive);
        warning.ShouldContain(named, Case.Sensitive);
    }

    [Fact]
    public async Task Criteria_whose_providers_the_agent_has_are_accepted_without_a_warning()
    {
        var definition = Definition(new HarnessSettings(), Todo, Background) with { CallableAgents = ["helper"] };

        var report = await ValidateAsync(definition);

        report.Valid.ShouldBeTrue(string.Join(" ", report.Messages.Select(static message => message.Message)));
        Findings(report, Unavailable).ShouldBeEmpty();

        var log = new RecordingLoggers();
        var agent = await CompileAsync(log, definition);

        agent.GetService<BackgroundAgentsProvider>().ShouldNotBeNull();
        log.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_extension_that_adds_the_todo_provider_makes_the_criterion_work()
    {
        var extension = Adds(static () => new TodoProvider());
        var definition = Definition(new HarnessSettings { DisableTodoProvider = true }, Todo) with { ExtensionNames = ["adds"] };

        var report = await ValidateAsync(definition, extension);

        report.Valid.ShouldBeTrue(string.Join(" ", report.Messages.Select(static message => message.Message)));
        Findings(report, Unavailable).ShouldHaveSingleItem().Severity.ShouldBe(ValidationSeverity.Warning);

        var log = new RecordingLoggers();
        var agent = Compiler(log, extension).Compile(definition);

        agent.GetService<TodoProvider>().ShouldNotBeNull("the criterion asks the agent for it the same way");
        log.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public void An_extension_that_does_not_add_the_provider_leaves_the_warning_of_the_built_agent()
    {
        var log = new RecordingLoggers();

        _ = Compiler(log, new DelegateAgentExtension("adds", static _ => { }, null)).Compile(
            Definition(new HarnessSettings { DisableTodoProvider = true }, Todo) with { ExtensionNames = ["adds"] });

        log.Warnings.ShouldHaveSingleItem().ShouldContain(Unavailable, Case.Sensitive);
    }

    [Fact]
    public async Task An_extensions_own_mode_provider_is_seen_when_the_harness_one_is_off()
    {
        var extension = Adds(static () => new AgentModeProvider(new AgentModeProviderOptions
        {
            Modes = [new AgentModeProviderOptions.AgentMode("review", "Review only.")],
        }));
        var definition = OverModes(new HarnessSettings { DisableAgentModeProvider = true }, "review") with { ExtensionNames = ["adds"] };

        var report = await ValidateAsync(definition, extension);

        report.Valid.ShouldBeTrue(string.Join(" ", report.Messages.Select(static message => message.Message)));
        Findings(report, ModeUnknown).ShouldHaveSingleItem().Severity.ShouldBe(ValidationSeverity.Warning);

        var log = new RecordingLoggers();
        var agent = Compiler(log, extension).Compile(definition);

        agent.GetService<AgentModeProvider>().ShouldNotBeNull();
        log.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_framework_mode_name_is_warned_about_when_only_an_extension_can_bring_the_provider()
    {
        var extension = new DelegateAgentExtension("adds", static _ => { }, null);
        var definition = OverModes(new HarnessSettings { DisableAgentModeProvider = true }, "plan") with { ExtensionNames = ["adds"] };

        var report = await ValidateAsync(definition, extension);

        report.Valid.ShouldBeTrue();
        Findings(report, ModeUnknown).ShouldHaveSingleItem().Message.ShouldContain(nameof(HarnessSettings.DisableAgentModeProvider), Case.Sensitive);

        var log = new RecordingLoggers();
        _ = Compiler(log, extension).Compile(definition);

        log.Warnings.ShouldHaveSingleItem().ShouldContain(nameof(HarnessSettings.DisableAgentModeProvider), Case.Sensitive);
    }

    [Fact]
    public async Task A_blank_mode_is_refused_when_only_an_extension_can_bring_the_provider()
    {
        var definition = OverModes(new HarnessSettings { DisableAgentModeProvider = true }, " ") with { ExtensionNames = ["adds"] };

        var report = await ValidateAsync(definition, new DelegateAgentExtension("adds", static _ => { }, null));

        Findings(report, ModeUnknown).ShouldHaveSingleItem().Severity.ShouldBe(ValidationSeverity.Error);
    }

    private static DelegateAgentExtension Adds(Func<AIContextProvider> provider)
        => new(
            "adds",
            context => context.HarnessAgentOptions!.AIContextProviders =
                [.. context.HarnessAgentOptions.AIContextProviders ?? [], provider()],
            null);

    private static List<ValidationMessage> Findings(AgentValidationReport report, string code)
        => [.. report.Messages.Where(message => string.Equals(message.Code, code, StringComparison.Ordinal))];

    private static AgentDefinition Definition(HarnessSettings harness, params string[] kinds)
        => WithLoop(harness, kinds.Select(static kind => new LoopCriterion { Kind = kind }));

    private static AgentDefinition OverModes(HarnessSettings harness, params string[] todoModes)
        => WithLoop(harness, [new LoopCriterion { Kind = Todo, Modes = todoModes }]);

    private static AgentDefinition WithLoop(HarnessSettings harness, IEnumerable<LoopCriterion> criteria)
        => TestData.Definition(harness: harness with { Loop = new LoopSettings { Criteria = [.. criteria] } });

    private static FakeAgentCatalog Helper()
        => new([new AgentDescriptor { Name = "helper", Origin = AgentDefinitionOrigin.Code, SourceName = "code" }]);

    private static async Task<AgentValidationReport> ValidateAsync(AgentDefinition definition, IAgentExtension? extension = null)
    {
        var models = TestData.Providers(new FakeModelProvider());
        var tools = TestData.Registry();
        var catalog = Helper();
        var options = Options.Create(new TraconOptions());
        var tenantContext = new SingleTenantContext(options);
        var skills = new AgentSkillCatalog([], new InMemoryAgentSkillStore(), tenantContext, options);
        var compiler = new AgentDefinitionCompiler(models, tools, new AgentCompilationServices
        {
            Skills = skills,
            CallableAgents = new CallableAgentResolver(catalog),
            TenantContext = tenantContext,
            AgentExtensions = extension is null ? [] : [extension],
        });
        var validator = new AgentDefinitionValidator(models, tools, skills, catalog, compiler, options);

        return await validator.ValidateAsync(definition, TestContext.Current.CancellationToken);
    }

    private static AgentDefinitionCompiler Compiler(RecordingLoggers log, IAgentExtension? extension = null)
        => new(
            TestData.Providers(new FakeModelProvider()),
            TestData.Registry(),
            new AgentCompilationServices
            {
                LoggerFactory = log,
                CallableAgents = new CallableAgentResolver(Helper()),
                TenantContext = new FixedTenantContext("default"),
                AgentExtensions = extension is null ? [] : [extension],
            });

    // Resolves the callable agents first, as the catalog does.
    private static async Task<AIAgent> CompileAsync(RecordingLoggers log, AgentDefinition definition)
    {
        var compiler = Compiler(log);
        var callable = await compiler.ResolveCallableAgentsAsync(definition, TestContext.Current.CancellationToken);

        return await compiler.CompileAsync(definition, callable, culture: null, TestContext.Current.CancellationToken);
    }

    /// <summary>Keeps the warnings the compiler writes; other categories are the framework's.</summary>
    private sealed class RecordingLoggers : ILoggerFactory
    {
        private readonly ConcurrentQueue<string> _warnings = new();

        public IReadOnlyList<string> Warnings => [.. _warnings];

        public ILogger CreateLogger(string categoryName) => new Recorder(categoryName, _warnings);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private sealed class Recorder(string category, ConcurrentQueue<string> warnings) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull
                => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (logLevel == LogLevel.Warning && category.StartsWith("Tracon", StringComparison.Ordinal))
                {
                    warnings.Enqueue(formatter(state, exception));
                }
            }
        }
    }
}
#pragma warning restore MAAI001
