using System.Reflection;
using System.Text.RegularExpressions;

namespace Tracon.Core.UnitTests.Architecture;

/// <summary>
/// The list of live signals is a wire contract: a type added to it must be named by the run endpoint's description
/// and by its own documentation, which ship.
/// </summary>
public sealed class RunLiveSignalsTests
{
    private static readonly string[] Live =
    [
        RunEventCustomTypes.Citation,
        RunEventCustomTypes.Content,
        RunEventCustomTypes.Context,
        RunEventCustomTypes.ToolProgress,
    ];

    [Fact]
    public void The_live_list_is_exactly_these_reserved_types()
    {
        var reserved = typeof(RunEventCustomTypes)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(static field => field.IsLiteral && field.FieldType == typeof(string) && !string.Equals(field.Name, nameof(RunEventCustomTypes.ReservedPrefix), StringComparison.Ordinal))
            .Select(static field => (string)field.GetRawConstantValue()!)
            .ToList();

        reserved.ShouldNotBeEmpty();
        reserved.Where(RunLiveSignals.IsLive).Order(StringComparer.Ordinal).ShouldBe(Live.Order(StringComparer.Ordinal));
        RunLiveSignals.IsLive("contoso.citation").ShouldBeFalse();
        RunLiveSignals.IsLive(null).ShouldBeFalse();
    }

    [Fact]
    public void The_run_endpoint_description_names_every_live_signal()
    {
        var source = RepositorySourceSnapshot.ReadAllText(Path.Combine(
            RepositorySourceSnapshot.Root, "src", "Tracon.AspNetCore", "Endpoints", "AgentEndpoints.cs"));

        foreach (var type in Live)
        {
            source.ShouldContain($"'{type}'", Case.Sensitive);
        }
    }

    [Fact]
    public void Each_live_signal_documents_both_streams_that_send_it()
    {
        var source = RepositorySourceSnapshot.ReadAllText(Path.Combine(
            RepositorySourceSnapshot.Root, "src", "Tracon.Abstractions", "Runs", "RunEventCustomTypes.cs"));
        var names = new[] { nameof(RunEventCustomTypes.Citation), nameof(RunEventCustomTypes.Content), nameof(RunEventCustomTypes.Context), nameof(RunEventCustomTypes.ToolProgress) };

        foreach (var name in names)
        {
            var documentation = Regex.Match(
                source,
                $@"((?:^[ \t]*///.*\r?\n)+)[ \t]*public const string {name} =",
                RegexOptions.Multiline,
                TimeSpan.FromSeconds(5)).Groups[1].Value;

            documentation.ShouldContain("live stream", Case.Sensitive, name);
            documentation.ShouldContain("CUSTOM", Case.Sensitive, name);
        }
    }
}
