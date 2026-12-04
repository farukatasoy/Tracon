using System.Collections.Concurrent;

namespace Tracon.Core.UnitTests.Architecture;

/// <summary>
/// One in-memory read of the repository's <c>src/</c> and <c>tests/</c> trees, shared by the
/// architecture tests that scan them.
/// </summary>
/// <remarks>
/// <para>
/// Most architecture tests walk <c>src/</c> on their own and read the same files again: each
/// walk lists about 1 500 files and each read pulls them from disk. The members here keep the
/// signatures of <see cref="Directory.EnumerateFiles(string, string, SearchOption)"/>,
/// <see cref="File.ReadAllText(string)"/>, <see cref="File.ReadAllLines(string)"/> and
/// <see cref="File.ReadLines(string)"/>, so a test switches by its type name only and keeps
/// every filter of its own.
/// </para>
/// <para>
/// A listing comes from the cache only for a recursive <c>*</c> or <c>*.cs</c> search of a
/// directory inside <c>src/</c> or <c>tests/</c>. The cached listing is the result of the very
/// same <see cref="Directory.EnumerateFiles(string, string, SearchOption)"/> call on the tree
/// root, narrowed to the directory, so the file set and its order equal a direct walk. Any other
/// call, and any path outside the two trees (a test's own temporary directory, a baseline file),
/// goes to the disk as before.
/// </para>
/// <para>
/// The trees do not change while the test process runs. Every cache is filled at most once:
/// the listings through <see cref="Lazy{T}"/> with
/// <see cref="LazyThreadSafetyMode.ExecutionAndPublication"/>, the file texts through a
/// concurrent dictionary of the same kind of <see cref="Lazy{T}"/>, because test classes run
/// in parallel.
/// </para>
/// </remarks>
internal static class RepositorySourceSnapshot
{
    private static readonly string[] CachedTrees = ["src", "tests"];

    private static readonly string[] CachedPatterns = ["*", "*.cs"];

    private static readonly Lazy<string> LazyRoot = new(FindRepositoryRoot, LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Dictionary<(string Tree, string Pattern), Lazy<string[]>> Listings = CreateListings();

    private static readonly ConcurrentDictionary<string, Lazy<string>> Texts = new(StringComparer.Ordinal);

    /// <summary>The repository root: the nearest directory above the test binary that holds <c>Tracon.slnx</c>.</summary>
    public static string Root => LazyRoot.Value;

    /// <summary>
    /// Lists the files of <paramref name="path"/> as <see cref="Directory.EnumerateFiles(string, string, SearchOption)"/>
    /// does; a recursive <c>*</c> or <c>*.cs</c> search inside <c>src/</c> or <c>tests/</c> is served from memory.
    /// </summary>
    public static IEnumerable<string> EnumerateFiles(string path, string searchPattern, SearchOption searchOption)
    {
        if (searchOption == SearchOption.AllDirectories
            && TryFindTree(path) is { } tree
            && Listings.TryGetValue((tree, searchPattern), out var listing))
        {
            var treeRoot = Path.Combine(Root, tree);

            if (string.Equals(path, treeRoot, StringComparison.Ordinal))
            {
                return listing.Value;
            }

            var prefix = path + Path.DirectorySeparatorChar;

            return listing.Value.Where(file => file.StartsWith(prefix, StringComparison.Ordinal));
        }

        return Directory.EnumerateFiles(path, searchPattern, searchOption);
    }

    /// <summary>Reads a file as <see cref="File.ReadAllText(string)"/> does; a C# file inside <c>src/</c> or <c>tests/</c> is read once.</summary>
    public static string ReadAllText(string path)
    {
        if (!IsCacheable(path))
        {
            return File.ReadAllText(path);
        }

        return Texts.GetOrAdd(
            path,
            static key => new Lazy<string>(() => File.ReadAllText(key), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
    }

    /// <summary>Reads the lines of a file as <see cref="File.ReadAllLines(string)"/> does, from the cached text.</summary>
    public static string[] ReadAllLines(string path)
        => IsCacheable(path) ? [.. SplitLines(ReadAllText(path))] : File.ReadAllLines(path);

    /// <summary>Reads the lines of a file as <see cref="File.ReadLines(string)"/> does, from the cached text.</summary>
    public static IEnumerable<string> ReadLines(string path)
        => IsCacheable(path) ? SplitLines(ReadAllText(path)) : File.ReadLines(path);

    private static Dictionary<(string Tree, string Pattern), Lazy<string[]>> CreateListings()
    {
        var listings = new Dictionary<(string Tree, string Pattern), Lazy<string[]>>();

        foreach (var tree in CachedTrees)
        {
            foreach (var pattern in CachedPatterns)
            {
                listings[(tree, pattern)] = new Lazy<string[]>(
                    () => [.. Directory.EnumerateFiles(Path.Combine(Root, tree), pattern, SearchOption.AllDirectories)],
                    LazyThreadSafetyMode.ExecutionAndPublication);
            }
        }

        return listings;
    }

    /// <summary>
    /// The cached tree that holds <paramref name="path"/>, or <see langword="null"/>. A path the walk would write
    /// differently (relative, with a trailing separator or a <c>..</c> segment) is not served from the cache.
    /// </summary>
    private static string? TryFindTree(string path)
    {
        if (!Path.IsPathFullyQualified(path)
            || !string.Equals(Path.GetFullPath(path), path, StringComparison.Ordinal)
            || Path.EndsInDirectorySeparator(path))
        {
            return null;
        }

        foreach (var tree in CachedTrees)
        {
            var treeRoot = Path.Combine(Root, tree);

            if (string.Equals(path, treeRoot, StringComparison.Ordinal)
                || path.StartsWith(treeRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                return tree;
            }
        }

        return null;
    }

    /// <summary>
    /// Only C# source is kept in memory. The baselines and snapshots beside the tests are text files that a refresh
    /// run rewrites and reads back in the same process; they always come from the disk.
    /// </summary>
    private static bool IsCacheable(string path)
        => path.EndsWith(".cs", StringComparison.Ordinal)
           && Path.IsPathFullyQualified(path)
           && Path.GetDirectoryName(path) is { } directory
           && TryFindTree(directory) is not null;

    /// <summary>Splits text into lines with the rules of <see cref="StreamReader.ReadLine"/>, which the file readers use.</summary>
    private static IEnumerable<string> SplitLines(string text)
    {
        using var reader = new StringReader(text);

        while (reader.ReadLine() is { } line)
        {
            yield return line;
        }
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
