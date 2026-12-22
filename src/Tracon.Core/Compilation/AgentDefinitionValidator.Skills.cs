namespace Tracon;

/// <summary>The skill settings step of <see cref="AgentDefinitionValidator"/>.</summary>
internal sealed partial class AgentDefinitionValidator
{
    /// <summary>
    /// Refuses more skills than one agent may name, local and remote together: building such an agent fails at
    /// every run, so it is refused when it is saved.
    /// </summary>
    /// <param name="definition">The definition.</param>
    /// <param name="messages">The report's messages.</param>
    private void CheckSkillCount(AgentDefinition definition, List<ValidationMessage> messages)
    {
        var limit = _options.Value.Skills.MaxSkillsPerAgent;
        var count = definition.SkillNames.Count + definition.McpSkills.Count;

        if (count <= limit)
        {
            return;
        }

        messages.Add(new ValidationMessage
        {
            Severity = ValidationSeverity.Error,
            Code = ValidationCodes.InvalidSetting,
            Message = $"Agent '{definition.Name}' names {count} skills; an agent can have at most {limit} skills.",
            Path = definition.McpSkills.Count > 0 ? "mcpSkills" : "skillNames",
        });
    }

    /// <summary>Reports the broken rules of the definition's remote skill references (<see cref="McpSkillRules"/>).</summary>
    /// <param name="definition">The definition.</param>
    /// <param name="messages">The report's messages.</param>
    private static void CheckMcpSkills(AgentDefinition definition, List<ValidationMessage> messages)
    {
        foreach (var problem in McpSkillRules.Check(definition))
        {
            messages.Add(new ValidationMessage
            {
                Severity = ValidationSeverity.Error,
                Code = problem.Code,
                Message = problem.Message,
                Path = problem.Path,
            });
        }
    }

    /// <summary>The code of the warning about skill settings on an agent that names no skill.</summary>
    internal const string SkillSettingsWithoutSkillsCode = ValidationCodes.SkillSettingsWithoutSkills;

    /// <summary>
    /// Warns when a definition carries <see cref="AgentDefinition.Skills"/> but names no skill, so
    /// the settings change nothing.
    /// </summary>
    /// <param name="definition">The definition.</param>
    /// <param name="messages">The report's messages.</param>
    /// <remarks>
    /// A warning, not an error: a form that keeps the settings while the author clears the skill list
    /// is not a mistake the compiler needs to stop.
    /// </remarks>
    private static void CheckSkillSettings(AgentDefinition definition, List<ValidationMessage> messages)
    {
        if (definition.Skills is null || definition.SkillNames.Count > 0 || definition.McpSkills.Count > 0)
        {
            return;
        }

        messages.Add(new ValidationMessage
        {
            Severity = ValidationSeverity.Warning,
            Code = SkillSettingsWithoutSkillsCode,
            Message = $"Agent '{definition.Name}' sets {nameof(AgentDefinition.Skills)}, but names no skill in " +
                      $"{nameof(AgentDefinition.SkillNames)}, so the settings change nothing.",
            Path = "skills",
        });
    }
}
