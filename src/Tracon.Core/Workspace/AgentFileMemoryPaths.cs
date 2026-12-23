using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Tracon;

/// <summary>
/// The shape of the directory that holds an agent's file memory and text search files, and the names and paths
/// that may address it from outside a run.
/// </summary>
/// <remarks>
/// <para>
/// The directory is <c>{tenant}/{agent}</c>. It carries no user. Every session of a plain agent reads the same files; a
/// harness agent gives each session a folder of its own inside it. The compiler writes under it and the management
/// endpoints read and delete it, and both take it from <see cref="Root"/>, so the two cannot drift apart.
/// </para>
/// <para>
/// The tenant is used as the tenant context gives it, not folded here: a directory the endpoints built another
/// way than the write path would not find what the agent wrote.
/// </para>
/// </remarks>
internal static class AgentFileMemoryPaths
{
    /// <summary>Whether this runtime decomposes a name: with invariant globalization it leaves it as it is.</summary>
    private static readonly bool s_normalizes = !string.Equals("\u00E9".Normalize(NormalizationForm.FormD), "\u00E9", StringComparison.Ordinal);

    /// <summary>Gets the directory of one agent of one tenant, with no leading <c>/</c>.</summary>
    /// <param name="tenantId">The tenant, as the tenant context gives it.</param>
    /// <param name="agentName">The agent.</param>
    /// <returns>The directory.</returns>
    internal static string Root(string tenantId, string agentName) => tenantId + "/" + agentName;

    /// <summary>
    /// Answers whether a name can be addressed as one directory from outside a run.
    /// </summary>
    /// <param name="agentName">The name as it came in.</param>
    /// <param name="storeKeepsNames">
    /// <see langword="true"/> for the SQL file stores, which keep a path as written; see <see cref="SharesDirectory"/>.
    /// </param>
    /// <returns><see langword="true"/> when the name is one segment below the tenant.</returns>
    /// <remarks>
    /// <para>
    /// Refused: the directory of every session workspace under any letter case or Unicode form (<see cref="Fold"/>), a
    /// <c>/</c> or a <c>\</c> and the escaped <c>/</c> a route value keeps, a <c>.</c> or <c>..</c> segment, a
    /// control character, a trailing blank (the SQL store trims the end of a directory, which would reach the name
    /// without it), a trailing <c>.</c> on a store that may drop it (a Windows disk does), and a name longer than a
    /// stored path can be.
    /// </para>
    /// <para>
    /// A leading blank is part of the name: the tenant comes first in the path, so no store trims it. A reserved name
    /// is refused with a leading blank too, in case a store of the application trims each segment.
    /// </para>
    /// <para>
    /// Whether the directory also holds another agent's files is a second question: <see cref="SharesDirectory"/>.
    /// </para>
    /// </remarks>
    internal static bool IsAgentName([NotNullWhen(true)] string? agentName, bool storeKeepsNames)
    {
        if (string.IsNullOrWhiteSpace(agentName)
            || agentName.Length >= SessionWorkspacePaths.MaxPathLength
            || !IsOneSegment(agentName)
            || (!storeKeepsNames && agentName[^1] == '.')
            || agentName.Contains("%2F", StringComparison.OrdinalIgnoreCase)
            || agentName.Any(char.IsControl))
        {
            return false;
        }

        return agentName.TrimStart() is not ("." or "..") && !IsReserved(agentName);
    }

    /// <summary>
    /// Answers whether a name is one directory below the tenant: it holds no <c>/</c> and no <c>\</c>, and does not end
    /// with a blank, which a store that trims a path drops.
    /// </summary>
    /// <param name="agentName">The name.</param>
    /// <returns><see langword="true"/> when it is.</returns>
    /// <remarks>The compiler gives no file memory and no text search to an agent whose name is not.</remarks>
    internal static bool IsOneSegment(string agentName)
        => agentName.Length > 0
            && !char.IsWhiteSpace(agentName[^1])
            && agentName.IndexOfAny(['/', '\\']) < 0;

    /// <summary>Answers whether a name reaches the directory of the session workspaces.</summary>
    /// <param name="agentName">The name.</param>
    /// <returns><see langword="true"/> when it does.</returns>
    /// <remarks>
    /// Folded for every store: a disk that ignores case or form would open the workspaces under such a spelling.
    /// </remarks>
    internal static bool IsReserved(string agentName)
        => Fold(agentName.TrimStart()).StartsWith(SessionWorkspacePaths.RootName, StringComparison.Ordinal);

    /// <summary>
    /// Answers whether the directory of <paramref name="agentName"/> can hold the files of the agent named
    /// <paramref name="otherName"/> too.
    /// </summary>
    /// <param name="agentName">The name a caller asked for; <see cref="IsAgentName"/> holds for it.</param>
    /// <param name="otherName">The name of an agent of the same tenant.</param>
    /// <param name="storeKeepsNames">
    /// <see langword="true"/> for the SQL file stores, which keep a path as written and compare it case-sensitively. Any
    /// other store is taken to fold letter case and Unicode form (<see cref="Fold"/>), to read <c>\</c> as <c>/</c> and
    /// to drop empty segments, as the Microsoft Agent Framework's in-memory and file system stores can.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when another agent's files can lie in the directory; <see langword="false"/> for the same
    /// name.
    /// </returns>
    internal static bool SharesDirectory(string agentName, string otherName, bool storeKeepsNames)
    {
        if (string.Equals(agentName, otherName, StringComparison.Ordinal))
        {
            return false;
        }

        if (storeKeepsNames)
        {
            return otherName.StartsWith(agentName + "/", StringComparison.Ordinal);
        }

        var segments = otherName.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);

        return segments.Length > 0 && MayBeSame(segments[0], agentName);
    }

    /// <summary>
    /// Answers whether a store that ignores letter case and Unicode form may keep two names as one directory.
    /// </summary>
    /// <param name="left">A name.</param>
    /// <param name="right">Another name.</param>
    /// <returns><see langword="true"/> when it may; a false match only refuses a name.</returns>
    internal static bool MayBeSame(string left, string right) => MayBeSame(left, right, s_normalizes);

    /// <inheritdoc cref="MayBeSame(string, string)"/>
    /// <param name="left">A name.</param>
    /// <param name="right">Another name.</param>
    /// <param name="normalizes">Whether the runtime decomposes a name; it does not with invariant globalization.</param>
    /// <remarks>
    /// Without decomposition a composed letter and its decomposed form cannot be compared. Two names that both hold
    /// letters outside ASCII are then taken as one when the ASCII letters of one are found, in order, in the other: a
    /// decomposition only adds base letters.
    /// </remarks>
    internal static bool MayBeSame(string left, string right, bool normalizes)
    {
        if (string.Equals(FoldAs(left, normalizes), FoldAs(right, normalizes), StringComparison.Ordinal))
        {
            return true;
        }

        if (normalizes || Ascii.IsValid(left) || Ascii.IsValid(right))
        {
            return false;
        }

        var (first, second) = (AsciiOf(left), AsciiOf(right));

        return HoldsInOrder(first, second) || HoldsInOrder(second, first);

        static string AsciiOf(string name)
            => string.Concat(FoldAs(name, normalizes: false).Where(char.IsAscii));

        static bool HoldsInOrder(string longer, string shorter)
        {
            var found = 0;

            foreach (var letter in longer)
            {
                if (found < shorter.Length && shorter[found] == letter)
                {
                    found++;
                }
            }

            return found == shorter.Length;
        }
    }

    /// <summary>
    /// Decides what a name reaches in a store that may open one directory under several spellings.
    /// </summary>
    /// <param name="tenantId">The tenant, as the tenant context gives it.</param>
    /// <param name="agentName">The name asked for; <see cref="IsAgentName"/> and no <see cref="SharesDirectory"/> refusal hold.</param>
    /// <param name="isCatalogAgent">Whether an agent of the tenant has exactly this name.</param>
    /// <param name="tenantDirectories">The directories the store lists at its root.</param>
    /// <param name="agentDirectories">
    /// The directories the store lists below a tenant directory; only those below the caller's tenant are read.
    /// </param>
    /// <returns>The decision.</returns>
    /// <remarks>
    /// <para>
    /// A tenant is case-insensitive, so a directory that differs only in letter case is the tenant's. One that only looks
    /// like it (<see cref="Fold"/>, or trailing dots and blanks a Windows disk drops) is refused.
    /// </para>
    /// <para>
    /// Below the tenant: no directory that folds to the name means the agent has no file memory. One that does is the
    /// agent's when it has exactly the name, or when an agent of the tenant has exactly the name (no other agent's folds
    /// to it, or <see cref="SharesDirectory"/> would have refused). Otherwise it is refused: the store may open it under
    /// the name, and nobody can say whose it is.
    /// </para>
    /// <para>
    /// A directory is read and deleted under the path the agent writes. When that path holds nothing,
    /// <see cref="DirectoryLookup.Others"/> are the directories that must hold nothing too before the answer may be empty.
    /// </para>
    /// </remarks>
    internal static DirectoryLookup Decide(
        string tenantId,
        string agentName,
        bool isCatalogAgent,
        IReadOnlyCollection<string> tenantDirectories,
        IReadOnlyCollection<(string Tenant, string Agent)> agentDirectories)
    {
        var tenants = tenantDirectories.Where(tenant => string.Equals(tenant, tenantId, StringComparison.OrdinalIgnoreCase)).ToList();

        if (tenants.Count == 0)
        {
            var wanted = tenantId.TrimEnd('.', ' ');
            var looksAlike = tenantDirectories.Any(tenant => MayBeSame(tenant.TrimEnd('.', ' '), wanted));

            return new DirectoryLookup(looksAlike ? DirectoryAccess.Refused : DirectoryAccess.None);
        }

        var similar = agentDirectories
            .Where(directory => tenants.Contains(directory.Tenant, StringComparer.Ordinal)
                                && MayBeSame(directory.Agent, agentName))
            .ToList();

        if (similar.Count == 0)
        {
            return new DirectoryLookup(DirectoryAccess.None);
        }

        if (!isCatalogAgent && !similar.Exists(directory => string.Equals(directory.Agent, agentName, StringComparison.Ordinal)))
        {
            return new DirectoryLookup(DirectoryAccess.Refused, similar[0].Agent);
        }

        return new DirectoryLookup(DirectoryAccess.Open)
        {
            Others = similar
                .Where(directory => !string.Equals(directory.Tenant, tenantId, StringComparison.Ordinal)
                                    || !string.Equals(directory.Agent, agentName, StringComparison.Ordinal))
                .ToList(),
        };
    }

    /// <summary>
    /// Folds a name for a comparison with a disk that ignores letter case and Unicode form: compatibility decomposition
    /// and letter case, with the letters that fold into two letters or into an ASCII letter mapped by hand.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <returns>The folded name.</returns>
    /// <remarks>
    /// At least as wide as what such a disk joins, so a false match only refuses a name. With invariant globalization the
    /// runtime decomposes nothing and keeps the long s, so the letters mapped by hand are what is left of it;
    /// <see cref="MayBeSame(string, string)"/> compares such names another way.
    /// </remarks>
    internal static string Fold(string name) => FoldAs(name, normalizes: true);

    private static string FoldAs(string name, bool normalizes)
    {
        var cased = (normalizes ? Decompose(name) : name).ToUpperInvariant().ToLowerInvariant();
        var folded = new StringBuilder(cased.Length);

        foreach (var letter in cased)
        {
            folded.Append(letter switch
            {
                '\u00DF' or '\u1E9E' => "ss",
                '\u017F' => "s",
                '\u212A' => "k",
                '\u0130' => "i\u0307",
                '\uFB00' => "ff",
                '\uFB01' => "fi",
                '\uFB02' => "fl",
                '\uFB03' => "ffi",
                '\uFB04' => "ffl",
                '\uFB05' or '\uFB06' => "st",
                _ => null,
            } ?? letter.ToString());
        }

        return normalizes ? Decompose(folded.ToString()) : folded.ToString();
    }

    private static string Decompose(string name)
    {
        try
        {
            return name.Normalize(NormalizationForm.FormKD);
        }
        catch (ArgumentException)
        {
            // A lone surrogate is not text; no disk keeps such a name in another form.
            return name;
        }
    }

    /// <summary>
    /// Makes the stored path of one file of an agent's directory from the relative path a listing gave.
    /// </summary>
    /// <param name="root">The agent's directory, as <see cref="Root"/> gives it.</param>
    /// <param name="relativePath">The path below the directory.</param>
    /// <param name="storedPath">The stored path, with no leading <c>/</c>.</param>
    /// <returns>
    /// <see langword="false"/> when the path does not name a file below the directory: it is empty, absolute, has an
    /// empty, <c>.</c> or <c>..</c> segment, a <c>\</c> or a control character, or the whole stored path would be
    /// longer than the store keeps.
    /// </returns>
    /// <remarks>
    /// The path is refused, never cleaned: a listing gives the path exactly as the store keeps it.
    /// </remarks>
    internal static bool TryGetFilePath(string root, string? relativePath, [NotNullWhen(true)] out string? storedPath)
    {
        storedPath = null;

        if (string.IsNullOrEmpty(relativePath)
            || relativePath.Contains('\\', StringComparison.Ordinal)
            || relativePath.Any(char.IsControl))
        {
            return false;
        }

        foreach (var segment in relativePath.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..")
            {
                return false;
            }
        }

        var path = root + "/" + relativePath;

        // The stored path has a leading "/".
        if (path.Length + 1 > SessionWorkspacePaths.MaxPathLength)
        {
            return false;
        }

        storedPath = path;

        return true;
    }
}

/// <summary>What a name reaches in a store that may open one directory under several spellings.</summary>
internal enum DirectoryAccess
{
    /// <summary>No directory the name could open: the agent has no file memory.</summary>
    None,

    /// <summary>The directory is the agent's: read and delete it under the path the agent writes.</summary>
    Open,

    /// <summary>A directory that may be the same one is not known to be the agent's: refuse.</summary>
    Refused,
}

/// <summary>The decision of <see cref="AgentFileMemoryPaths.Decide"/>.</summary>
/// <param name="Access">What the name reaches.</param>
/// <param name="Similar">
/// The directory below the caller's tenant that made the name refused; <see langword="null"/> when the tenant did.
/// </param>
internal sealed record DirectoryLookup(DirectoryAccess Access, string? Similar = null)
{
    /// <summary>
    /// Gets the other directories the store may open under the name, which must be empty before an empty answer.
    /// </summary>
    public IReadOnlyList<(string Tenant, string Agent)> Others { get; init; } = [];
}
