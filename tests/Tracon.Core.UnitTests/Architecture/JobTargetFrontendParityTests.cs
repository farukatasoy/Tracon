using System.Reflection;
using System.Text.RegularExpressions;

namespace Tracon.Core.UnitTests.Architecture;

/// <summary>
/// Keeps the console's job target table (<c>lib/job-target.ts</c>) in step with <see cref="JobHandlerKeys"/>.
/// </summary>
/// <remarks>
/// The job screen links a job's target and names the way to run it again by handler key, and a key it does not know is a
/// consumer's: its target stays plain text. A built-in key added here and not there would compile on both sides and lose
/// its link silently, so the two sets must be equal.
/// </remarks>
public sealed partial class JobTargetFrontendParityTests
{
    [GeneratedRegex(@"^\s*'(?<key>tracon\.[a-z0-9._-]+)':\s*\{", RegexOptions.CultureInvariant | RegexOptions.Multiline, matchTimeoutMilliseconds: 5000)]
    private static partial Regex TableEntryPattern();

    [Fact]
    public void The_console_job_target_table_lists_exactly_the_built_in_handler_keys()
    {
        var constants = typeof(JobHandlerKeys)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(static field => field.IsLiteral && field.FieldType == typeof(string) && !string.Equals(field.Name, nameof(JobHandlerKeys.ReservedPrefix), StringComparison.Ordinal))
            .Select(static field => (string)field.GetRawConstantValue()!)
            .ToList();

        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "Tracon.UI", "frontend", "src", "lib", "job-target.ts"));
        var table = TableEntryPattern()
            .Matches(source)
            .Select(static match => match.Groups["key"].Value)
            .ToList();

        constants.ShouldNotBeEmpty("The scan found no handler key constant: JobHandlerKeys changed its shape.");
        table.ShouldNotBeEmpty("The scan found no table entry: job-target.ts moved or its shape changed.");

        constants.Except(table, StringComparer.Ordinal).ToList()
            .ShouldBeEmpty("every JobHandlerKeys constant needs an entry in job-target.ts");
        table.Except(constants, StringComparer.Ordinal).ToList()
            .ShouldBeEmpty("job-target.ts must not list a key JobHandlerKeys does not have");
        JobHandlerKeys.BuiltIn.Order(StringComparer.Ordinal).ShouldBe(constants.Order(StringComparer.Ordinal));
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Tracon.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new InvalidOperationException(
                $"Repository root not found. Searched upwards from '{AppContext.BaseDirectory}' for Tracon.slnx.");
    }
}
