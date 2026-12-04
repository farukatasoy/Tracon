namespace Tracon.Core.UnitTests.Architecture;

/// <summary>
/// The shared source snapshot must give every architecture test what a direct disk read gives: the same files, in
/// the same order, with the same text. A snapshot that silently dropped a file would turn every gate that reads it
/// green on a tree it never saw.
/// </summary>
public sealed class RepositorySourceSnapshotTests
{
    public static TheoryData<string, string> CachedWalks() => new()
    {
        { "src", "*.cs" },
        { "src", "*" },
        { "tests", "*.cs" },
        { "src/Tracon.Core", "*.cs" },
        { "tests/Tracon.Core.UnitTests/Architecture", "*.cs" },
    };

    [Theory]
    [MemberData(nameof(CachedWalks))]
    public void A_cached_listing_equals_a_direct_walk(string directory, string pattern)
    {
        var path = Path.Combine([RepositorySourceSnapshot.Root, .. directory.Split('/')]);

        var cached = RepositorySourceSnapshot.EnumerateFiles(path, pattern, SearchOption.AllDirectories).ToList();
        var direct = Directory.EnumerateFiles(path, pattern, SearchOption.AllDirectories).ToList();

        cached.ShouldNotBeEmpty($"The walk of {directory} found no file; the repository root was not resolved.");
        cached.ShouldBe(direct, $"The cached walk of {directory} ({pattern}) differs from the disk walk.");
    }

    [Fact]
    public void Every_cached_source_text_equals_the_disk()
    {
        var source = Path.Combine(RepositorySourceSnapshot.Root, "src");
        var differing = new List<string>();

        foreach (var file in RepositorySourceSnapshot.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories))
        {
            if (!string.Equals(RepositorySourceSnapshot.ReadAllText(file), File.ReadAllText(file), StringComparison.Ordinal)
                || !RepositorySourceSnapshot.ReadAllLines(file).SequenceEqual(File.ReadAllLines(file), StringComparer.Ordinal)
                || !RepositorySourceSnapshot.ReadLines(file).SequenceEqual(File.ReadLines(file), StringComparer.Ordinal))
            {
                differing.Add(Path.GetRelativePath(RepositorySourceSnapshot.Root, file));
            }
        }

        differing.ShouldBeEmpty("The cached text or lines of these files differ from a disk read.");
    }

    [Fact]
    public void A_directory_outside_the_two_trees_is_read_from_the_disk()
    {
        var directory = Directory.CreateTempSubdirectory("tracon-snapshot-test");

        try
        {
            var file = Path.Combine(directory.FullName, "Sample.cs");
            File.WriteAllText(file, "first\r\nsecond\n");

            RepositorySourceSnapshot.EnumerateFiles(directory.FullName, "*.cs", SearchOption.AllDirectories).ShouldBe([file]);
            RepositorySourceSnapshot.ReadAllLines(file).ShouldBe(["first", "second"]);

            File.WriteAllText(file, "changed");

            RepositorySourceSnapshot.ReadAllText(file).ShouldBe("changed", "A file outside src/ and tests/ must not be cached.");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void A_path_written_another_way_is_walked_on_the_disk()
    {
        var source = Path.Combine(RepositorySourceSnapshot.Root, "src") + Path.DirectorySeparatorChar;

        var cached = RepositorySourceSnapshot.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories).ToList();

        cached.ShouldBe(Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories).ToList());
    }
}
