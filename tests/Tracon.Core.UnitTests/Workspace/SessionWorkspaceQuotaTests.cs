using Microsoft.Agents.AI;

namespace Tracon.Core.UnitTests.Workspace;

/// <summary>
/// The usage the workspace endpoint reports is the usage the write check compares: the bytes of the text and a fixed
/// amount for each file.
/// </summary>
// MAAI001: AgentFileStore is marked "evaluation purposes only"
#pragma warning disable MAAI001
public sealed class SessionWorkspaceQuotaTests : IDisposable
{
    public void Dispose() => TraconRunContext.SetCurrent(null);

    [Theory]
    [InlineData(0, 0, 1024, 0)]
    [InlineData(1, 0, 1024, 1024)]
    [InlineData(3, 100, 1024, 100 + (3 * 1024))]
    [InlineData(2, 50, 0, 50)]
    public void Each_file_counts_its_bytes_and_the_row_amount(int files, long bytes, long overhead, long expected)
        => SessionWorkspaceQuota.Used(new AgentFileTreeUsage(files, bytes), overhead).ShouldBe(expected);

    [Fact]
    public async Task A_write_that_fits_the_reported_usage_exactly_is_taken_and_one_byte_more_is_refused()
    {
        var raw = new InMemoryAgentFileStore();
        var limits = WorkspaceTestSupport.Limits(file: 1000, session: 2 * (10 + 16), tenant: 100_000, overhead: 16);
        var store = WorkspaceTestSupport.Store(raw, limits: limits);
        var tree = new GenericAgentFileTree(raw);
        var root = SessionWorkspacePaths.SessionRoot("acme", "session-1");
        TraconRunContext.SetCurrent(WorkspaceTestSupport.Run("acme", "drafter", "session-1"));

        await store.WriteAsync("first.md", "0123456789");
        var used = SessionWorkspaceQuota.Used(await tree.MeasureAsync("acme", root, CancellationToken.None), 16);
        used.ShouldBe(26);

        // The room left is the limit less the reported usage, less the row amount of the new file.
        var room = (int)(limits.CurrentValue.MaxSessionBytes - used - 16);

        (await Should.ThrowAsync<TraconException>(async () => await store.WriteAsync("second.md", new string('x', room + 1))))
            .Message.ShouldStartWith("Workspace quota reached");

        await store.WriteAsync("second.md", new string('x', room));

        SessionWorkspaceQuota.Used(await tree.MeasureAsync("acme", root, CancellationToken.None), 16).ShouldBe(limits.CurrentValue.MaxSessionBytes);
    }
}
#pragma warning restore MAAI001
