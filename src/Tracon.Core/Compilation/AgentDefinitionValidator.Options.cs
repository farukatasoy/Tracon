namespace Tracon;

/// <summary>The framework provider settings step of <see cref="AgentDefinitionValidator"/>.</summary>
internal sealed partial class AgentDefinitionValidator
{
    /// <summary>
    /// Reports the text search, compaction threshold, agent mode and skill instruction settings that cannot
    /// take effect.
    /// </summary>
    /// <param name="definition">The definition.</param>
    /// <param name="messages">The report's messages.</param>
    /// <remarks>The rules are the compiler's own (<see cref="DefinitionOptionRules.FindProblems"/>).</remarks>
    private static void CheckOptionSettings(AgentDefinition definition, List<ValidationMessage> messages)
    {
        foreach (var problem in DefinitionOptionRules.FindProblems(definition))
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
}
