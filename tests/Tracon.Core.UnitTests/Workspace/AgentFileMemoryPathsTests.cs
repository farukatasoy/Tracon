namespace Tracon.Core.UnitTests.Workspace;

/// <summary>
/// The names and paths that may address an agent's file memory from outside a run. A route value cannot carry every
/// one of them to the endpoint, so the rules are pinned here too.
/// </summary>
public sealed class AgentFileMemoryPathsTests
{
    [Theory]
    [InlineData("noter")]
    [InlineData("acme-2")]
    [InlineData("a_me")]
    [InlineData("a[c]me")]
    [InlineData("support bot")]
    [InlineData("v1..2")]
    [InlineData("~scratch")]
    [InlineData(" noter")]
    public void A_single_segment_name_addresses_its_directory(string name)
        => AgentFileMemoryPaths.IsAgentName(name).ShouldBeTrue();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("a%2fb")]
    [InlineData("~workspace")]
    [InlineData("~WorkSpace")]
    [InlineData("~workspaces")]
    [InlineData(" ..")]
    [InlineData(" .")]
    [InlineData(" ~workspace")]
    [InlineData("noter ")]
    [InlineData("noter\t")]
    [InlineData("no\u0000ter")]
    public void A_name_that_could_reach_another_directory_is_refused(string? name)
        => AgentFileMemoryPaths.IsAgentName(name).ShouldBeFalse();

    [Fact]
    public void A_name_longer_than_a_stored_path_is_refused()
        => AgentFileMemoryPaths.IsAgentName(new string('a', SessionWorkspacePaths.MaxPathLength)).ShouldBeFalse();

    [Theory]
    [InlineData("acme", "acme", false, false)]
    [InlineData("acme", "acme", true, false)]
    [InlineData("acme", "ACME", false, true)]
    [InlineData("acme", "ACME", true, false)]
    [InlineData("acme", "acme-2", false, false)]
    [InlineData("acme", "acme2", false, false)]
    [InlineData("support", "support/v2", false, true)]
    [InlineData("support", "support/v2", true, true)]
    [InlineData("support", "SUPPORT/v2", false, true)]
    [InlineData("support", "SUPPORT/v2", true, false)]
    [InlineData("support", "support\\v2", false, true)]
    [InlineData("support", "support\\v2", true, false)]
    [InlineData("support", "/support", false, true)]
    [InlineData("support", "/support", true, false)]
    [InlineData("support", "support/", false, true)]
    [InlineData("support", "support/", true, true)]
    [InlineData("support", "team/support", false, false)]
    [InlineData("support", "supporting/v2", false, false)]
    [InlineData(" lead", "lead", false, false)]
    public void A_directory_is_shared_when_another_name_can_write_into_it(string name, string other, bool storeKeepsNames, bool shared)
        => AgentFileMemoryPaths.SharesDirectory(name, other, storeKeepsNames).ShouldBe(shared);

    [Theory]
    [InlineData("notes.md")]
    [InlineData("guide/handbook.md")]
    [InlineData("a%2F..%2Fb")]
    [InlineData("..hidden")]
    public void A_file_of_the_directory_has_its_stored_path(string relative)
    {
        AgentFileMemoryPaths.TryGetFilePath("default/noter", relative, out var stored).ShouldBeTrue();
        stored.ShouldBe("default/noter/" + relative);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../other/notes.md")]
    [InlineData("guide/..")]
    [InlineData("/notes.md")]
    [InlineData("notes.md/")]
    [InlineData("guide//notes.md")]
    [InlineData("guide\\notes.md")]
    [InlineData("a\nb")]
    public void A_path_that_leaves_the_directory_is_refused(string? relative)
        => AgentFileMemoryPaths.TryGetFilePath("default/noter", relative, out _).ShouldBeFalse();

    [Fact]
    public void The_stored_path_is_at_most_the_length_the_store_keeps()
    {
        const string Root = "default/noter";
        // One "/" before the stored path and one after the directory.
        var longest = new string('a', SessionWorkspacePaths.MaxPathLength - Root.Length - 2);

        AgentFileMemoryPaths.TryGetFilePath(Root, longest, out _).ShouldBeTrue();
        AgentFileMemoryPaths.TryGetFilePath(Root, longest + "a", out _).ShouldBeFalse();
    }
}
