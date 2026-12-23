using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Context compaction strategy production.
/// </summary>
// MAAI001: Microsoft.Agents.AI.Compaction.* is marked "evaluation purposes
// only". Compaction setup is kept in a single file; only this file is
// updated if MAF changes this API. (same pattern
#pragma warning disable MAAI001
public sealed partial class AgentDefinitionCompiler
{
    private const int DefaultMinimumPreservedTurns = 2;
    private const int DefaultMinimumPreservedGroups = 4;
    private const int DefaultContextWindowMaxOutputTokens = 4096;

    // The ContextWindow and Pipeline strategies do not expose a
    // CompactionTrigger parameter (they set up/carry their own internal
    // triggers). In these cases, ObservedCompactionStrategy's own trigger is
    // used as a stand-in: the actual gating is left entirely to the internal strategy/strategies.
    private static readonly CompactionTrigger AlwaysTrigger = static _ => true;

    /// <summary>
    /// Builds an executable <see cref="CompactionStrategy"/> from a
    /// definition's compaction settings.
    /// </summary>
    /// <param name="definition">The definition being compiled.</param>
    /// <param name="summarizationClient">
    /// The client built beforehand for <see cref="ResolveSummarizationBinding"/>.
    /// Required when the strategy summarizes; ignored otherwise.
    /// </param>
    /// <returns>
    /// <see langword="null"/> - the definition does not want compaction
    /// (<see cref="AgentDefinition.Compaction"/> is empty or
    /// <see cref="CompactionStrategyKind.None"/>).
    /// </returns>
    /// <exception cref="TraconCompilationException">
    /// The selected strategy requires a trigger but none was given, or
    /// <see cref="CompactionSettings.MaxContextWindowTokens"/> is missing for
    /// <see cref="CompactionStrategyKind.ContextWindow"/>.
    /// </exception>
    // internal (not private): so structural decisions such as the Pipeline's
    // fixed order can be tested directly. CompactionProvider does not leak
    // this strategy outward, so tests cannot reach it another way.
    internal ObservedCompactionStrategy? BuildCompactionStrategy(AgentDefinition definition, IChatClient? summarizationClient)
    {
        var settings = definition.Compaction;

        if (settings is null || settings.Strategy == CompactionStrategyKind.None)
        {
            return null;
        }

        var trigger = BuildTrigger(settings);
        var requiresTrigger = settings.Strategy is not (CompactionStrategyKind.ContextWindow);

        if (requiresTrigger && trigger is null)
        {
            throw new TraconCompilationException(
                $"Agent '{definition.Name}' selected the '{settings.Strategy}' compaction strategy " +
                "but gave no trigger (at least one of TriggerTokens/TriggerMessages/TriggerTurns is required).")
            {
                AgentName = definition.Name,
            };
        }

        CompactionStrategy inner = settings.Strategy switch
        {
            CompactionStrategyKind.SlidingWindow => new SlidingWindowCompactionStrategy(
                trigger!, settings.MinimumPreservedTurns ?? DefaultMinimumPreservedTurns, target: null),

            CompactionStrategyKind.Truncation => new TruncationCompactionStrategy(
                trigger!, settings.MinimumPreservedGroups ?? DefaultMinimumPreservedGroups, target: null),

            CompactionStrategyKind.ToolResult => new ToolResultCompactionStrategy(
                trigger!, settings.MinimumPreservedGroups ?? DefaultMinimumPreservedGroups, target: null),

            CompactionStrategyKind.Summarization => new SummarizationCompactionStrategy(
                TrackSummarizationUsage(definition, summarizationClient),
                trigger!,
                settings.MinimumPreservedGroups ?? DefaultMinimumPreservedGroups,
                settings.SummarizationPrompt,
                target: null),

            CompactionStrategyKind.ContextWindow => BuildContextWindowStrategy(definition, settings),

            // The order is fixed and documented: ToolResult -> SlidingWindow -> Summarization.
            // A free order produces a configuration surface that is hard to
            // understand in the UI.
            CompactionStrategyKind.Pipeline => new PipelineCompactionStrategy(
            [
                new ToolResultCompactionStrategy(
                    trigger!, settings.MinimumPreservedGroups ?? DefaultMinimumPreservedGroups, target: null),
                new SlidingWindowCompactionStrategy(
                    trigger!, settings.MinimumPreservedTurns ?? DefaultMinimumPreservedTurns, target: null),
                new SummarizationCompactionStrategy(
                    TrackSummarizationUsage(definition, summarizationClient),
                    trigger!,
                    settings.MinimumPreservedGroups ?? DefaultMinimumPreservedGroups,
                    settings.SummarizationPrompt,
                    target: null),
            ]),

            _ => throw new TraconCompilationException(
                $"Agent '{definition.Name}' selected an unknown compaction strategy: '{settings.Strategy}'.")
            {
                AgentName = definition.Name,
            },
        };

        return new ObservedCompactionStrategy(inner, trigger ?? AlwaysTrigger, target: null);
    }

    /// <summary>
    /// The compaction the framework's harness would build from its options: the strategy they name, or the context window
    /// one when both token limits are set.
    /// </summary>
    /// <param name="options">The options, after the definition and the extensions have set them.</param>
    /// <returns>The strategy; <see langword="null"/> when the harness would not compact.</returns>
    private static CompactionStrategy? HarnessCompaction(HarnessAgentOptions options)
        => options switch
        {
            { DisableCompaction: true } => null,
            { CompactionStrategy: { } strategy } => strategy,

            // The framework's own thresholds: it applies them when no strategy is named.
            { MaxContextWindowTokens: { } window, MaxOutputTokens: { } output }
                => new ContextWindowCompactionStrategy(window, output, toolEvictionThreshold: 0.5, truncationThreshold: 0.8),
            _ => null,
        };

    /// <summary>
    /// Builds a single <see cref="CompactionTrigger"/> from the configured
    /// trigger fields. When more than one is set, they are combined so that
    /// any one of them firing triggers compaction.
    /// </summary>
    /// <returns><see langword="null"/> when no trigger field is set.</returns>
    private static CompactionTrigger? BuildTrigger(CompactionSettings settings)
    {
        List<CompactionTrigger>? triggers = null;

        if (settings.TriggerTokens is { } tokens)
        {
            (triggers ??= []).Add(CompactionTriggers.TokensExceed(tokens));
        }

        if (settings.TriggerMessages is { } messages)
        {
            (triggers ??= []).Add(CompactionTriggers.MessagesExceed(messages));
        }

        if (settings.TriggerTurns is { } turns)
        {
            (triggers ??= []).Add(CompactionTriggers.TurnsExceed(turns));
        }

        return triggers switch
        {
            null => null,
            { Count: 1 } single => single[0],
            _ => CompactionTriggers.Any([.. triggers]),
        };
    }

    /// <remarks>
    /// When <see cref="CompactionSettings.MaxContextWindowTokens"/>
    /// is not given, it is DERIVED from <see cref="ModelDescriptor.ContextWindowTokens"/>
    /// in the catalog instead of failing compilation outright — the value the
    /// user would otherwise have to copy in by hand already sits on the model
    /// binding. Compilation fails only when NEITHER source has a value, and
    /// the message names both fields so the user knows which one to fill in.
    /// </remarks>
    private ContextWindowCompactionStrategy BuildContextWindowStrategy(AgentDefinition definition, CompactionSettings settings)
    {
        var maxContextWindowTokens = settings.MaxContextWindowTokens
            ?? FindModelDescriptor(definition.Model.Provider, definition.Model.Model)?.ContextWindowTokens;

        if (maxContextWindowTokens is not { } resolvedMaxContextWindowTokens)
        {
            throw new TraconCompilationException(
                $"Agent '{definition.Name}' selected the ContextWindow compaction strategy but did not " +
                $"supply {nameof(CompactionSettings.MaxContextWindowTokens)}, and its model " +
                $"('{definition.Model.Provider}/{definition.Model.Model}') has no context window size in " +
                $"the catalog either. Set {nameof(CompactionSettings.MaxContextWindowTokens)} explicitly.")
            {
                AgentName = definition.Name,
            };
        }

        var maxOutputTokens = settings.MaxOutputTokens
            ?? definition.Model.MaxOutputTokens
            ?? DefaultContextWindowMaxOutputTokens;

        // The definition's thresholds passed DefinitionOptionRules, which mirrors the strategy's own argument rules.
        // An unset one keeps Tracon's value, not the framework's (0.8 for truncation).
        return new ContextWindowCompactionStrategy(
            resolvedMaxContextWindowTokens,
            maxOutputTokens,
            toolEvictionThreshold: settings.ToolEvictionThreshold ?? DefinitionOptionRules.DefaultToolEvictionThreshold,
            truncationThreshold: settings.TruncationThreshold ?? DefinitionOptionRules.DefaultTruncationThreshold);
    }

    /// <summary>
    /// Resolves the model the summarization call runs on.
    /// </summary>
    /// <returns>
    /// The binding, or <see langword="null"/> when the definition's compaction
    /// strategy does not summarize.
    /// </returns>
    /// <remarks>
    /// Order: the agent's own <see cref="CompactionSettings.SummarizationModel"/>
    /// → the application-wide utility model → the agent's own model.
    /// </remarks>
    private ModelBinding? ResolveSummarizationBinding(AgentDefinition definition)
        => definition.Compaction is { Strategy: CompactionStrategyKind.Summarization or CompactionStrategyKind.Pipeline } settings
            ? settings.SummarizationModel ?? _utilityModel ?? definition.Model
            : null;

    /// <summary>
    /// Wraps the summarization client with a token tracker that knows the
    /// summarizer's model, so the run prices those tokens at that model.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The client was not built before the agent: a defect in the compiler, not in the definition.
    /// </exception>
    private SideChannelUsageTrackingChatClient TrackSummarizationUsage(
        AgentDefinition definition,
        IChatClient? summarizationClient)
        => summarizationClient is not null && ResolveSummarizationBinding(definition) is { } binding
            ? SideChannelUsageTrackingChatClient.ForCompaction(summarizationClient, binding)
            : throw new InvalidOperationException(
                $"Agent '{definition.Name}' summarizes during compaction, but its summarization client was not " +
                "built before the agent.");
}
#pragma warning restore MAAI001
