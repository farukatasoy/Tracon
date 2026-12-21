using System.Text.RegularExpressions;

namespace Tracon.Core.UnitTests.Architecture;

/// <summary>
/// Keeps the UI retention panel target list in sync with <see cref="RetentionTargets.All"/>.
/// </summary>
public sealed partial class RetentionPanelTargetsTests
{
    [GeneratedRegex(@"\{\s*value:\s*'(?<target>[a-z_]+)'\s*,\s*label:", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 5000)]
    private static partial Regex TargetEntryPattern();

    [Fact]
    public void The_ui_retention_panel_lists_every_known_retention_target()
    {
        var panelPath = Path.Combine(
            FindRepositoryRoot(),
            "src",
            "Tracon.UI",
            "frontend",
            "src",
            "components",
            "retention-panel.tsx");

        var source = File.ReadAllText(panelPath);
        var uiTargets = TargetEntryPattern()
            .Matches(source)
            .Select(static m => m.Groups["target"].Value)
            .ToHashSet(StringComparer.Ordinal);

        var missing = RetentionTargets.All.Where(target => !uiTargets.Contains(target)).ToList();
        var extra = uiTargets.Where(target => !RetentionTargets.IsKnown(target)).ToList();

        missing.ShouldBeEmpty("every RetentionTargets.All entry must appear in retention-panel.tsx");
        extra.ShouldBeEmpty("retention-panel.tsx must not list unknown retention targets");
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
