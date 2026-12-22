namespace Tracon;

/// <summary>One definition setting that cannot take effect as written.</summary>
/// <param name="Code">The validation code.</param>
/// <param name="Message">The sentence that names the setting and the rule.</param>
/// <param name="Path">The JSON path of the setting in the definition.</param>
internal sealed record DefinitionOptionProblem(string Code, string Message, string Path);

/// <summary>
/// The rules of the settings that tune a framework provider: the file text search, the context-window
/// compaction thresholds, the harness modes and the skill instruction.
/// </summary>
/// <remarks>
/// One rule for two readers: the validator reports every problem with its path, and the compiler stops on
/// them, so a definition written in code meets the same refusal as one saved over HTTP. Each rule is checked
/// when the definition is written, because the framework's own checks would fail only while the agent is built
/// or, for some settings, not at all: a setting with nothing to act on would be dropped without a word.
/// </remarks>
internal static class DefinitionOptionRules
{
    /// <summary>The share of the context window above which tool results are dropped, when the definition gives none.</summary>
    internal const double DefaultToolEvictionThreshold = 0.5;

    /// <summary>The share of the context window above which old messages are removed, when the definition gives none.</summary>
    internal const double DefaultTruncationThreshold = 0.7;

    /// <summary>The most modes a definition may name; every one goes into the instructions of every model call.</summary>
    internal const int MaxAgentModes = 16;

    /// <summary>The placeholder of the skill instruction where the framework writes the skill list.</summary>
    internal const string SkillsPlaceholder = "{skills}";

    /// <summary>Lists every problem of the settings of <paramref name="definition"/>.</summary>
    /// <param name="definition">The definition.</param>
    /// <returns>The problems; empty when every setting can take effect.</returns>
    public static IReadOnlyList<DefinitionOptionProblem> FindProblems(AgentDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        var problems = new List<DefinitionOptionProblem>();

        CheckTextSearch(definition, problems);
        CheckCompactionThresholds(definition, problems);
        CheckAgentModes(definition, problems);
        CheckSkillInstruction(definition, problems);

        return problems;
    }

    private static void CheckTextSearch(AgentDefinition definition, List<DefinitionOptionProblem> problems)
    {
        if (definition.Memory is not { EnableTextSearch: false } memory)
        {
            return;
        }

        if (memory.TextSearchTime == TextSearchTime.BeforeEachTurn && memory.TextSearchCitationsPrompt is null)
        {
            return;
        }

        var path = memory.TextSearchTime == TextSearchTime.BeforeEachTurn
            ? "memory.textSearchCitationsPrompt"
            : "memory.textSearchTime";

        problems.Add(new DefinitionOptionProblem(
            ValidationCodes.TextSearchSettingsWithoutTextSearch,
            $"Agent '{definition.Name}' sets text search options, but {nameof(MemorySettings)}.{nameof(MemorySettings.EnableTextSearch)} " +
            "is off, so they would change nothing. Turn the text search on or remove the options.",
            path));
    }

    private static void CheckCompactionThresholds(AgentDefinition definition, List<DefinitionOptionProblem> problems)
    {
        if (definition.Compaction is not { } compaction
            || (compaction.ToolEvictionThreshold is null && compaction.TruncationThreshold is null))
        {
            return;
        }

        if (compaction.Strategy != CompactionStrategyKind.ContextWindow)
        {
            problems.Add(new DefinitionOptionProblem(
                ValidationCodes.CompactionThresholdWithoutContextWindow,
                $"Agent '{definition.Name}' sets a compaction threshold, but only the {nameof(CompactionStrategyKind.ContextWindow)} " +
                $"strategy reads one, and its strategy is {compaction.Strategy}.",
                compaction.ToolEvictionThreshold is null ? "compaction.truncationThreshold" : "compaction.toolEvictionThreshold"));
            return;
        }

        var valid = CheckThreshold(definition, compaction.ToolEvictionThreshold, "compaction.toolEvictionThreshold", problems);
        valid &= CheckThreshold(definition, compaction.TruncationThreshold, "compaction.truncationThreshold", problems);

        if (!valid)
        {
            return;
        }

        var eviction = compaction.ToolEvictionThreshold ?? DefaultToolEvictionThreshold;
        var truncation = compaction.TruncationThreshold ?? DefaultTruncationThreshold;

        if (truncation < eviction)
        {
            problems.Add(new DefinitionOptionProblem(
                ValidationCodes.InvalidCompactionThreshold,
                FormattableString.Invariant(
                    $"Agent '{definition.Name}' would truncate at {truncation} of the context window and evict tool results only at {eviction}: ") +
                "the truncation threshold cannot be below the tool eviction threshold. An unset value is " +
                FormattableString.Invariant($"{DefaultToolEvictionThreshold} for eviction and {DefaultTruncationThreshold} for truncation."),
                compaction.TruncationThreshold is null ? "compaction.toolEvictionThreshold" : "compaction.truncationThreshold"));
        }
    }

    // Written so that NaN, which no comparison holds for, is refused too.
    private static bool CheckThreshold(
        AgentDefinition definition,
        double? value,
        string path,
        List<DefinitionOptionProblem> problems)
    {
        if (value is not { } threshold || (threshold > 0 && threshold <= 1))
        {
            return true;
        }

        problems.Add(new DefinitionOptionProblem(
            ValidationCodes.InvalidCompactionThreshold,
            FormattableString.Invariant(
                $"Agent '{definition.Name}' sets a compaction threshold of {threshold}; it must be greater than 0 and at most 1."),
            path));

        return false;
    }

    private static void CheckAgentModes(AgentDefinition definition, List<DefinitionOptionProblem> problems)
    {
        if (definition.Harness is not { } harness)
        {
            return;
        }

        if (harness.Modes is not { } modes)
        {
            if (harness.DefaultMode is not null)
            {
                problems.Add(new DefinitionOptionProblem(
                    ValidationCodes.InvalidAgentMode,
                    $"Agent '{definition.Name}' sets {nameof(HarnessSettings.DefaultMode)}, but names no modes in " +
                    $"{nameof(HarnessSettings.Modes)}.",
                    "harness.defaultMode"));
            }

            return;
        }

        if (harness.DisableAgentModeProvider)
        {
            problems.Add(new DefinitionOptionProblem(
                ValidationCodes.AgentModesWithoutModeProvider,
                $"Agent '{definition.Name}' names modes, but {nameof(HarnessSettings.DisableAgentModeProvider)} " +
                "turns the mode provider off.",
                "harness.modes"));
        }

        if (modes.Count is 0 or > MaxAgentModes)
        {
            problems.Add(new DefinitionOptionProblem(
                ValidationCodes.InvalidAgentMode,
                $"Agent '{definition.Name}' names {modes.Count} modes; it must name between 1 and {MaxAgentModes}.",
                "harness.modes"));
            return;
        }

        // Case-insensitive on purpose: the model writes the name it passes to mode_set, and two modes that
        // differ only in case would be one to it.
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var index = 0; index < modes.Count; index++)
        {
            var mode = modes[index];

            if (mode is null || !ToolNameRules.IsValid(mode.Name))
            {
                problems.Add(new DefinitionOptionProblem(
                    ValidationCodes.InvalidAgentMode,
                    $"Agent '{definition.Name}' has a mode without a valid name: mode names must match [A-Za-z0-9_-]{{1,64}}.",
                    $"harness.modes[{index}].name"));
                continue;
            }

            if (!names.Add(mode.Name))
            {
                problems.Add(new DefinitionOptionProblem(
                    ValidationCodes.InvalidAgentMode,
                    $"Agent '{definition.Name}' names the mode '{mode.Name}' more than once. Mode names are unique " +
                    "without regard to letter case.",
                    $"harness.modes[{index}].name"));
            }

            if (string.IsNullOrWhiteSpace(mode.Instructions))
            {
                problems.Add(new DefinitionOptionProblem(
                    ValidationCodes.InvalidAgentMode,
                    $"Agent '{definition.Name}' has a mode '{mode.Name}' with no instructions.",
                    $"harness.modes[{index}].instructions"));
            }
        }

        // The framework compares the default mode with exact case.
        if (harness.DefaultMode is { } defaultMode
            && !modes.Any(mode => mode is not null && string.Equals(mode.Name, defaultMode, StringComparison.Ordinal)))
        {
            problems.Add(new DefinitionOptionProblem(
                ValidationCodes.InvalidAgentMode,
                $"Agent '{definition.Name}' sets the default mode '{defaultMode}', which is not one of its modes.",
                "harness.defaultMode"));
        }
    }

    private static void CheckSkillInstruction(AgentDefinition definition, List<DefinitionOptionProblem> problems)
    {
        if (definition.Skills?.InstructionPrompt is not { } prompt
            || prompt.Contains(SkillsPlaceholder, StringComparison.Ordinal))
        {
            return;
        }

        problems.Add(new DefinitionOptionProblem(
            ValidationCodes.InvalidSkillInstructionPrompt,
            $"Agent '{definition.Name}' sets a skill instruction without the {SkillsPlaceholder} placeholder, " +
            "where the list of skills goes. Without it the model is never told which skills exist.",
            "skills.instructionPrompt"));
    }
}
