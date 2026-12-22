using Microsoft.Agents.AI;

namespace Tracon;

/// <summary>
/// The rules a definition's <see cref="AgentDefinition.McpSkills"/> must meet. Saving a definition reports them
/// and building the agent refuses them, so a definition that reaches the compiler another way (code, a store
/// written by hand) meets the same ones.
/// </summary>
internal static class McpSkillRules
{
    /// <summary>One broken rule: its validation code, its message and the path of the field.</summary>
    internal readonly record struct Problem(string Code, string Message, string Path);

    /// <summary>Lists what is wrong with a definition's remote skill references, one finding per entry at most.</summary>
    /// <param name="definition">The definition.</param>
    /// <returns>The findings; empty when the references are well formed.</returns>
    internal static IReadOnlyList<Problem> Check(AgentDefinition definition)
    {
        var references = definition.McpSkills;

        if (references.Count == 0)
        {
            return [];
        }

        var problems = new List<Problem>();

        if (definition.Skills is { DisableReadApproval: true })
        {
            problems.Add(new Problem(
                ValidationCodes.McpSkillReadApproval,
                $"Agent '{definition.Name}' names skills of an MCP server and turns " +
                $"{nameof(AgentDefinition.Skills)}.{nameof(SkillSettings.DisableReadApproval)} on. A remote skill is " +
                "third-party text, so loading and reading it always asks for approval.",
                "skills.disableReadApproval"));
        }

        // Skill names compare without case here: the chain keeps the first of two names that differ only in case.
        var taken = new HashSet<string>(definition.SkillNames, StringComparer.OrdinalIgnoreCase);

        for (var index = 0; index < references.Count; index++)
        {
            var path = $"mcpSkills[{index}]";

            if (references[index] is not { } reference)
            {
                problems.Add(new Problem(
                    ValidationCodes.InvalidMcpSkill,
                    $"Agent '{definition.Name}' has an empty entry in {nameof(AgentDefinition.McpSkills)}.",
                    path));
                continue;
            }

            if (Invalid(reference) is { } reason)
            {
                problems.Add(new Problem(
                    ValidationCodes.InvalidMcpSkill,
                    $"Agent '{definition.Name}' has an invalid MCP skill reference: {reason}",
                    path));
                continue;
            }

            if (!taken.Add(reference.Name))
            {
                problems.Add(new Problem(
                    ValidationCodes.McpSkillNameConflict,
                    $"Agent '{definition.Name}' names the skill '{reference.Name}' twice. A skill is loaded by its name, " +
                    $"so each name appears once in {nameof(AgentDefinition.SkillNames)} and " +
                    $"{nameof(AgentDefinition.McpSkills)} together.",
                    $"{path}.name"));
            }
        }

        return problems;
    }

    private static string? Invalid(McpSkillReference reference)
    {
        if (string.IsNullOrWhiteSpace(reference.Server))
        {
            return "the server name is missing.";
        }

        // The alphabet a server's name needs to be connected at all: it is the prefix of its tool names.
        if (!reference.Server.All(static character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-'))
        {
            return $"'{reference.Server}' is not an MCP server name. A name holds letters, digits, '_' and '-'.";
        }

        if (reference.Name is null || !AgentSkillFrontmatter.ValidateName(reference.Name, out var reason))
        {
            return $"'{reference.Name}' is not a skill name. Use lowercase letters, digits and single hyphens, at most 64 characters.";
        }

        if (reference.ContentSha256 is { } pin && !IsSha256Hex(pin))
        {
            return $"the content pin of '{reference.Name}' is not a SHA-256 digest of 64 hex characters.";
        }

        return null;
    }

    private static bool IsSha256Hex(string value)
    {
        if (value.Length != 64)
        {
            return false;
        }

        foreach (var character in value)
        {
            if (!char.IsAsciiHexDigit(character))
            {
                return false;
            }
        }

        return true;
    }
}
