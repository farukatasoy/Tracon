using System.Collections.Concurrent;
using Microsoft.Agents.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Compilation;

/// <summary>
/// The mode names of a <c>todoCompletion</c> loop criterion: the validator refuses a name the agent does not
/// have, and the compiler keeps a definition that carries one and logs a warning.
/// </summary>
// MAAI001: the harness options an extension sets are marked "evaluation purposes only"
#pragma warning disable MAAI001
public sealed class LoopCriterionModeTests
{
    private const string Code = "loop_criterion_mode_unknown";
    private static readonly AgentModeSettings Review = new() { Name = "review", Instructions = "Only point out problems." };
    private static readonly AgentModeSettings Write = new() { Name = "write", Instructions = "Rewrite the text." };

    [Theory]
    [InlineData("plan", "execute")]
    [InlineData("execute")]
    public async Task The_frameworks_modes_pass_when_the_definition_names_none(params string[] modes)
    {
        var report = await ValidateAsync(Definition(new HarnessSettings(), modes));

        report.Valid.ShouldBeTrue(string.Join(" ", report.Messages.Select(static message => message.Message)));
        report.Messages.ShouldNotContain(static message => string.Equals(message.Code, Code, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("exeucte")]
    [InlineData("Execute")]
    [InlineData("")]
    public async Task A_name_the_agent_does_not_have_is_refused_with_its_path(string unknown)
    {
        var report = await ValidateAsync(Definition(new HarnessSettings(), "plan", unknown));

        report.Valid.ShouldBeFalse();
        var finding = report.Messages.Where(static message => string.Equals(message.Code, Code, StringComparison.Ordinal)).ShouldHaveSingleItem();
        finding.Severity.ShouldBe(ValidationSeverity.Error);
        finding.Path.ShouldBe("harness.loop.criteria[0].modes[1]");
        finding.Message.ShouldContain($"'{unknown}'", Case.Sensitive);
    }

    [Fact]
    public async Task The_definitions_own_modes_replace_the_frameworks_ones()
    {
        var harness = new HarnessSettings { Modes = [Review, Write] };

        (await ValidateAsync(Definition(harness, "review", "write"))).Valid.ShouldBeTrue();

        var report = await ValidateAsync(Definition(harness, "plan"));

        report.Messages.Where(static message => string.Equals(message.Code, Code, StringComparison.Ordinal)).ShouldHaveSingleItem()
            .Message.ShouldContain("'review', 'write'", Case.Sensitive);
    }

    [Fact]
    public async Task Every_name_is_unknown_when_the_mode_provider_is_off()
    {
        var harness = new HarnessSettings { DisableAgentModeProvider = true };

        var report = await ValidateAsync(Definition(harness, "plan", "execute"));

        report.Messages.Where(static message => string.Equals(message.Code, Code, StringComparison.Ordinal)).Select(static message => message.Path)
            .ShouldBe(["harness.loop.criteria[0].modes[0]", "harness.loop.criteria[0].modes[1]"]);
        report.Messages.First(static message => string.Equals(message.Code, Code, StringComparison.Ordinal))
            .Message.ShouldContain(nameof(HarnessSettings.DisableAgentModeProvider), Case.Sensitive);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_criterion_without_modes_has_no_finding(bool providerOff)
    {
        var report = await ValidateAsync(Definition(new HarnessSettings { DisableAgentModeProvider = providerOff }));

        report.Messages.ShouldNotContain(static message => string.Equals(message.Code, Code, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_other_loop_findings_are_reported_beside_the_mode_finding()
    {
        var definition = Definition(new HarnessSettings(), "exeucte");
        var loop = definition.Harness!.Loop!;

        var report = await ValidateAsync(definition with
        {
            Harness = definition.Harness with { Loop = loop with { MaxIterations = 0 } },
        });

        report.Messages.Select(static message => message.Code)
            .ShouldBe(["loop_max_iterations_invalid", Code], ignoreOrder: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_definition_that_already_carries_an_unknown_name_compiles_and_warns(bool providerOff)
    {
        var log = new RecordingLoggers();
        var compiler = Compiler(log);
        var definition = Definition(new HarnessSettings { DisableAgentModeProvider = providerOff }, "exeucte");

        var agent = compiler.Compile(definition);

        agent.GetService<LoopAgent>().ShouldNotBeNull();
        var warning = log.Warnings.ShouldHaveSingleItem();
        warning.ShouldContain(definition.Name, Case.Sensitive);
        warning.ShouldContain("'exeucte'", Case.Sensitive);
        warning.ShouldContain("harness.loop.criteria[0].modes[0]", Case.Sensitive);
    }

    [Fact]
    public void A_definition_with_known_names_compiles_without_a_warning()
    {
        var log = new RecordingLoggers();

        _ = Compiler(log).Compile(Definition(new HarnessSettings(), "plan", "execute"));

        log.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public async Task Modes_that_an_extension_may_set_are_not_refused_and_are_checked_on_the_built_agent()
    {
        var extension = new DelegateAgentExtension(
            "modes",
            static context => context.HarnessAgentOptions!.AgentModeProviderOptions = new AgentModeProviderOptions
            {
                Modes = [new AgentModeProviderOptions.AgentMode("review", "Review only.")],
            },
            null);
        var definition = Definition(new HarnessSettings(), "review", "exeucte") with { ExtensionNames = ["modes"] };

        // The definition alone cannot tell which modes the extension sets, so the save is not refused. Both names
        // are outside the framework's modes, so the report warns about both.
        var report = await ValidateAsync(definition, extension);
        report.Valid.ShouldBeTrue(string.Join(" ", report.Messages.Select(static message => message.Message)));
        report.Messages.Where(static message => string.Equals(message.Code, Code, StringComparison.Ordinal))
            .ShouldAllBe(static message => message.Severity == ValidationSeverity.Warning);

        var log = new RecordingLoggers();
        _ = Compiler(log, extension).Compile(definition);

        var warning = log.Warnings.ShouldHaveSingleItem();
        warning.ShouldContain("'exeucte'", Case.Sensitive);
        warning.ShouldContain("'review'", Case.Sensitive);
    }

    [Fact]
    public async Task A_misspelled_name_with_an_extension_that_sets_no_modes_is_accepted_with_a_warning()
    {
        var extension = new DelegateAgentExtension("noop", static _ => { }, null);
        var definition = Definition(new HarnessSettings(), "plan", "exeucte") with { ExtensionNames = ["noop"] };

        var report = await ValidateAsync(definition, extension);

        report.Valid.ShouldBeTrue(string.Join(" ", report.Messages.Select(static message => message.Message)));
        var finding = report.Messages.Where(static message => string.Equals(message.Code, Code, StringComparison.Ordinal))
            .ShouldHaveSingleItem();
        finding.Severity.ShouldBe(ValidationSeverity.Warning);
        finding.Path.ShouldBe("harness.loop.criteria[0].modes[1]");
        finding.Message.ShouldContain("'exeucte'", Case.Sensitive);

        // The compiled agent knows its modes, so its warning names them.
        var log = new RecordingLoggers();
        _ = Compiler(log, extension).Compile(definition);
        log.Warnings.ShouldHaveSingleItem().ShouldContain("'plan', 'execute'", Case.Sensitive);
    }

    [Fact]
    public void A_null_mode_that_an_extension_adds_fails_as_a_compilation_error()
    {
        var extension = new DelegateAgentExtension(
            "modes",
            static context => context.HarnessAgentOptions!.AgentModeProviderOptions = new AgentModeProviderOptions
            {
                Modes = [null!],
            },
            null);
        var definition = Definition(new HarnessSettings(), "plan") with { ExtensionNames = ["modes"] };

        Should.Throw<TraconCompilationException>(() => Compiler(new RecordingLoggers(), extension).Compile(definition));
    }

    [Fact]
    public async Task A_blank_name_is_refused_even_when_an_extension_may_set_the_modes()
    {
        var extension = new DelegateAgentExtension("modes", static _ => { }, null);

        var report = await ValidateAsync(
            Definition(new HarnessSettings(), " ") with { ExtensionNames = ["modes"] },
            extension);

        report.Messages.Where(static message => string.Equals(message.Code, Code, StringComparison.Ordinal)).ShouldHaveSingleItem();
    }

    private static AgentDefinition Definition(HarnessSettings harness, params string[] modes)
        => TestData.Definition(harness: harness with
        {
            Loop = new LoopSettings { Criteria = [new LoopCriterion { Kind = "todoCompletion", Modes = modes }] },
        });

    private static async Task<AgentValidationReport> ValidateAsync(AgentDefinition definition, IAgentExtension? extension = null)
    {
        var models = TestData.Providers(new FakeModelProvider());
        var tools = TestData.Registry();
        var catalog = new FakeAgentCatalog([]);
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
                AgentExtensions = extension is null ? [] : [extension],
            });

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
