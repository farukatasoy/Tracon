using System.Text.Json;
using Tracon.AGUI.FunctionalTests.Infrastructure;

namespace Tracon.AGUI.FunctionalTests;

/// <summary>A setting of the AG-UI endpoint that cannot work fails when the endpoint is mapped, not on a request.</summary>
public sealed class TraconAGUIOptionsValidationTests
{
    private const string Client = "browser_tool";

    public static TheoryData<string, Action<TraconAGUIOptions>> Invalid => new()
    {
        { nameof(TraconAGUIOptions.MaxStateBytes), static options => options.MaxStateBytes = 0 },
        { nameof(TraconAGUIOptions.MaxContextBytes), static options => options.MaxContextBytes = -1 },
        { nameof(TraconAGUIOptions.MaxSnapshotMessages), static options => options.MaxSnapshotMessages = 0 },
        { nameof(TraconAGUIOptions.MaxSnapshotMessages), static options => options.MaxSnapshotMessages = 1001 },
        {
            "both_sets",
            static options =>
            {
                options.StateSnapshotTools.Add("both_sets");
                options.StateDeltaTools.Add("both_sets");
            }
        },
        { "empty", static options => options.StateSnapshotTools.Add(" ") },
        { Client, static options => options.StateDeltaTools.Add(Client) },
    };

    [Theory]
    [MemberData(nameof(Invalid))]
    public async Task A_setting_that_cannot_work_fails_the_mapping(string named, Action<TraconAGUIOptions> configure)
    {
        var exception = await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            await using var host = await StartAsync(configure);
        });

        exception.Message.ShouldContain(string.Equals(named, "empty", StringComparison.Ordinal) ? "cannot be empty" : named, Case.Sensitive);
    }

    [Fact]
    public async Task A_state_tool_nothing_registers_is_a_warning_and_the_limits_at_their_edges_are_taken()
    {
        await using var host = await StartAsync(static options =>
        {
            options.StateSnapshotTools.Add("not_registered");
            options.MaxSnapshotMessages = 1000;
            options.MaxStateBytes = 1;
            options.MaxContextBytes = 1;
        });

        host.Logs.Lines.ShouldContain(static line => line.StartsWith("Warning", StringComparison.Ordinal)
            && line.Contains("not_registered", StringComparison.Ordinal));
    }

    private static Task<AGUITestHost> StartAsync(Action<TraconAGUIOptions> configure)
        => AGUITestHost.StartAsync(
            builder => builder.AddClientTool(Client, "Runs in the browser.", JsonDocument.Parse(AGUIInputs.EmptySchema).RootElement.Clone()),
            configureAGUI: configure);
}
