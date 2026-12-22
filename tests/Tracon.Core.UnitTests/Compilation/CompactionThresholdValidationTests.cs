using Microsoft.Agents.AI.Compaction;
using Tracon.Core.UnitTests.Fakes;

namespace Tracon.Core.UnitTests.Compilation;

/// <summary>
/// The context-window compaction thresholds: the rule the validator and the compiler share mirrors the
/// strategy's own argument rules, and a valid value reaches the strategy.
/// </summary>
// MAAI001: Microsoft.Agents.AI.Compaction.* is "evaluation purposes only" — for structural validation.
#pragma warning disable MAAI001
public sealed class CompactionThresholdValidationTests
{
    [Theory]
    [InlineData(null, null, 0.5, 0.7)]
    [InlineData(0.3, null, 0.3, 0.7)]
    [InlineData(null, 1.0, 0.5, 1.0)]
    [InlineData(0.9, 0.9, 0.9, 0.9)]
    public void The_strategy_gets_the_definitions_thresholds_and_Tracons_values_for_the_unset_ones(
        double? eviction,
        double? truncation,
        double expectedEviction,
        double expectedTruncation)
    {
        var definition = Definition(CompactionStrategyKind.ContextWindow, eviction, truncation);

        DefinitionOptionRules.FindProblems(definition).ShouldBeEmpty();

        var strategy = Compiler().BuildCompactionStrategy(definition, summarizationClient: null)!.Inner
            .ShouldBeOfType<ContextWindowCompactionStrategy>();

        strategy.ToolEvictionThreshold.ShouldBe(expectedEviction);
        strategy.TruncationThreshold.ShouldBe(expectedTruncation);
    }

    [Theory]
    [InlineData(0.0, null, "compaction.toolEvictionThreshold")]
    [InlineData(-0.1, null, "compaction.toolEvictionThreshold")]
    [InlineData(1.01, null, "compaction.toolEvictionThreshold")]
    [InlineData(double.NaN, null, "compaction.toolEvictionThreshold")]
    [InlineData(null, 0.0, "compaction.truncationThreshold")]
    [InlineData(null, 2.0, "compaction.truncationThreshold")]
    [InlineData(0.9, 0.5, "compaction.truncationThreshold")]
    [InlineData(0.8, null, "compaction.toolEvictionThreshold")]
    [InlineData(null, 0.4, "compaction.truncationThreshold")]
    public void A_threshold_the_strategy_would_refuse_is_a_problem_and_stops_compilation(
        double? eviction,
        double? truncation,
        string path)
    {
        var definition = Definition(CompactionStrategyKind.ContextWindow, eviction, truncation);

        var problem = DefinitionOptionRules.FindProblems(definition).ShouldHaveSingleItem();

        problem.Code.ShouldBe("invalid_compaction_threshold");
        problem.Path.ShouldBe(path);

        var exception = Should.Throw<TraconCompilationException>(() => Compiler().Compile(definition));

        exception.Message.ShouldContain(problem.Message);
    }

    [Theory]
    [InlineData(CompactionStrategyKind.None)]
    [InlineData(CompactionStrategyKind.SlidingWindow)]
    [InlineData(CompactionStrategyKind.Truncation)]
    [InlineData(CompactionStrategyKind.ToolResult)]
    [InlineData(CompactionStrategyKind.Summarization)]
    [InlineData(CompactionStrategyKind.Pipeline)]
    public void A_threshold_for_another_strategy_is_a_problem_and_stops_compilation(CompactionStrategyKind kind)
    {
        var definition = Definition(kind, eviction: 0.4, truncation: null);

        var problem = DefinitionOptionRules.FindProblems(definition).ShouldHaveSingleItem();

        problem.Code.ShouldBe("compaction_threshold_without_context_window");
        problem.Path.ShouldBe("compaction.toolEvictionThreshold");
        Should.Throw<TraconCompilationException>(() => Compiler().Compile(definition));
    }

    private static AgentDefinition Definition(CompactionStrategyKind kind, double? eviction, double? truncation)
        => TestData.Definition() with
        {
            Compaction = new CompactionSettings
            {
                Strategy = kind,
                TriggerMessages = 20,
                MaxContextWindowTokens = 10_000,
                ToolEvictionThreshold = eviction,
                TruncationThreshold = truncation,
            },
        };

    private static AgentDefinitionCompiler Compiler()
        => new(TestData.Providers(new FakeModelProvider()), TestData.Registry());
}
#pragma warning restore MAAI001
