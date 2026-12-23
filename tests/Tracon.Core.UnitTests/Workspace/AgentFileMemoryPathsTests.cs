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
    {
        AgentFileMemoryPaths.IsAgentName(name, storeKeepsNames: true).ShouldBeTrue();
        AgentFileMemoryPaths.IsAgentName(name, storeKeepsNames: false).ShouldBeTrue();
    }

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
    [InlineData("~wor\u212Aspace")]
    [InlineData("~work\u017Fpace")]
    [InlineData("~WORK\u017FPACE")]
    [InlineData("\uFF5Eworkspace")]
    [InlineData("noter ")]
    [InlineData("noter\t")]
    [InlineData("no\u0000ter")]
    public void A_name_that_could_reach_another_directory_is_refused(string? name)
    {
        AgentFileMemoryPaths.IsAgentName(name, storeKeepsNames: true).ShouldBeFalse();
        AgentFileMemoryPaths.IsAgentName(name, storeKeepsNames: false).ShouldBeFalse();
    }

    [Theory]
    [InlineData("noter.")]
    [InlineData("noter...")]
    public void A_trailing_dot_is_a_name_of_its_own_only_on_a_store_that_keeps_names(string name)
    {
        AgentFileMemoryPaths.IsAgentName(name, storeKeepsNames: true).ShouldBeTrue();
        AgentFileMemoryPaths.IsAgentName(name, storeKeepsNames: false).ShouldBeFalse();
    }

    [Fact]
    public void A_name_longer_than_a_stored_path_is_refused()
        => AgentFileMemoryPaths.IsAgentName(new string('a', SessionWorkspacePaths.MaxPathLength), storeKeepsNames: true).ShouldBeFalse();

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

    /// <summary>Names a file system that ignores letter case and Unicode form can keep in one directory.</summary>
    [Theory]
    [InlineData("stra\u00DFe", "STRASSE")]
    [InlineData("STRASSE", "stra\u00DFe")]
    [InlineData("STRA\u1E9EE", "strasse")]
    [InlineData("caf\u00E9", "cafe\u0301")]
    [InlineData("cafe\u0301", "CAF\u00C9")]
    [InlineData("\u0130", "i\u0307")]
    [InlineData("\uFB01le", "file")]
    [InlineData("\u2126", "\u03C9")]
    [InlineData("~work\u017Fpace-x", "~workspace-x")]
    [InlineData("support", "\uFF33UPPORT/v2")]
    public void Names_that_differ_only_in_case_or_form_share_a_directory_on_a_store_that_folds_them(string name, string other)
    {
        AgentFileMemoryPaths.SharesDirectory(name, other, storeKeepsNames: false).ShouldBeTrue();
        AgentFileMemoryPaths.SharesDirectory(name, other, storeKeepsNames: true).ShouldBeFalse();
    }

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
