using Microsoft.Agents.AI;

namespace Tracon.Core.UnitTests.Workspace;

/// <summary>
/// The walk of a store that has no directory operations of its own lists and reads the session workspace in the unit the
/// SQL stores use.
/// </summary>
// MAAI001: AgentFileStore is marked "evaluation purposes only"
#pragma warning disable MAAI001
public sealed class GenericAgentFileTreeTests
{
    private readonly InMemoryAgentFileStore _store = new();

    [Fact]
    public async Task A_listing_gives_each_file_below_the_directory_its_UTF8_size_and_no_change_time()
    {
        var root = SessionWorkspacePaths.SessionRoot("acme", "session-1");
        await _store.WriteAsync(root + "/drafter/notes.md", "alpha");
        await _store.WriteAsync(root + "/drafter/reports/q3.md", "\u00E9\u20AC");
        await _store.WriteAsync(root + "/reviewer/notes.md", "beta");
        await _store.WriteAsync(SessionWorkspacePaths.SessionRoot("acme", "session-2") + "/drafter/notes.md", "another session");

        var items = await new GenericAgentFileTree(_store).ListAsync("acme", root, CancellationToken.None);

        items.OrderBy(static item => item.Path, StringComparer.Ordinal).ShouldBe(
        [
            new AgentFileTreeItem("drafter/notes.md", 5, null),
            new AgentFileTreeItem("drafter/reports/q3.md", 2 + 3, null),
            new AgentFileTreeItem("reviewer/notes.md", 4, null),
        ]);
    }

    [Fact]
    public async Task A_listing_adds_up_to_what_a_measure_of_the_same_directory_gives()
    {
        var root = SessionWorkspacePaths.SessionRoot("acme", "session-1");
        await _store.WriteAsync(root + "/drafter/a.md", "A\u011Fa\u00E7 \U0001F642");
        await _store.WriteAsync(root + "/drafter/b.md", string.Empty);
        var tree = new GenericAgentFileTree(_store);

        var items = await tree.ListAsync("acme", root, CancellationToken.None);
        var usage = await tree.MeasureAsync("acme", root, CancellationToken.None);

        items.Count.ShouldBe(usage.Files);
        items.Sum(static item => item.Bytes).ShouldBe(usage.Bytes);
    }

    [Fact]
    public async Task A_file_is_read_by_its_whole_path_and_a_missing_one_reads_as_null()
    {
        var path = SessionWorkspacePaths.AgentRoot("acme", "session-1", "drafter") + "/notes.md";
        await _store.WriteAsync(path, "alpha");
        var tree = new GenericAgentFileTree(_store);

        (await tree.ReadFileAsync("acme", path, CancellationToken.None)).ShouldBe("alpha");
        (await tree.ReadFileAsync("acme", path + ".bak", CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public void The_resolver_takes_the_store_itself_when_it_has_directory_operations_and_walks_it_otherwise()
    {
        AgentFileTreeResolver.Resolve(_store).ShouldBeOfType<GenericAgentFileTree>();
        Should.Throw<ArgumentNullException>(() => AgentFileTreeResolver.Resolve(null!));
    }
}
#pragma warning restore MAAI001
