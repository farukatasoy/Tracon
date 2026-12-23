using System.Diagnostics.CodeAnalysis;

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
    /// <summary>Gets the directory of one agent of one tenant, with no leading <c>/</c>.</summary>
    /// <param name="tenantId">The tenant, as the tenant context gives it.</param>
    /// <param name="agentName">The agent.</param>
    /// <returns>The directory.</returns>
    internal static string Root(string tenantId, string agentName) => tenantId + "/" + agentName;

    /// <summary>
    /// Answers whether a name can be addressed as one directory from outside a run.
    /// </summary>
    /// <param name="agentName">The name as it came in.</param>
    /// <returns><see langword="true"/> when the name is one segment below the tenant.</returns>
    /// <remarks>
    /// <para>
    /// Refused: the directory of every session workspace (any letter case, as the in-memory store folds it), a
    /// <c>/</c> or a <c>\</c> and the escaped <c>/</c> a route value keeps, a <c>.</c> or <c>..</c> segment, a
    /// control character, a trailing blank (the SQL store trims the end of a directory, which would reach the name
    /// without it), and a name longer than a stored path can be.
    /// </para>
    /// <para>
    /// A leading blank is part of the name: the tenant comes first in the path, so no store trims it. A reserved name
    /// is refused with a leading blank too, in case a store of the application trims each segment.
    /// </para>
    /// <para>
    /// Whether the directory also holds another agent's files is a second question: <see cref="SharesDirectory"/>.
    /// </para>
    /// </remarks>
    internal static bool IsAgentName([NotNullWhen(true)] string? agentName)
    {
        if (string.IsNullOrWhiteSpace(agentName)
            || agentName.Length >= SessionWorkspacePaths.MaxPathLength
            || char.IsWhiteSpace(agentName[^1])
            || agentName.IndexOfAny(['/', '\\']) >= 0
            || agentName.Contains("%2F", StringComparison.OrdinalIgnoreCase)
            || agentName.Any(char.IsControl))
        {
            return false;
        }

        var unpadded = agentName.TrimStart();

        return unpadded is not ("." or "..")
            && !unpadded.StartsWith(SessionWorkspacePaths.RootName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Answers whether the directory of <paramref name="agentName"/> can hold the files of the agent named
    /// <paramref name="otherName"/> too.
    /// </summary>
    /// <param name="agentName">The name a caller asked for; <see cref="IsAgentName"/> holds for it.</param>
    /// <param name="otherName">The name of an agent of the same tenant.</param>
    /// <param name="storeKeepsNames">
    /// <see langword="true"/> for the SQL file stores, which keep a path as written and compare it case-sensitively. Any
    /// other store is taken to fold letter case, to read <c>\</c> as <c>/</c> and to drop empty segments, as the
    /// Microsoft Agent Framework's in-memory and file system stores do.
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

        var written = string.Join('/', otherName.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries));

        return written.Equals(agentName, StringComparison.OrdinalIgnoreCase)
            || written.StartsWith(agentName + "/", StringComparison.OrdinalIgnoreCase);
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
