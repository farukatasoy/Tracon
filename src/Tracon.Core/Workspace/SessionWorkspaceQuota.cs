namespace Tracon;

/// <summary>
/// Counts what the files of a session workspace use against its limits, the one way the write check and the
/// workspace endpoint both count it.
/// </summary>
/// <remarks>
/// A file counts the UTF-8 bytes of its text and a fixed amount for its row
/// (<see cref="TraconWorkspaceOptions.FileOverheadBytes"/>), so empty files cannot pile up for free. A second copy of
/// this sum would drift from the first, and an operator would read a number the write check does not refuse at.
/// </remarks>
internal static class SessionWorkspaceQuota
{
    /// <summary>Gets what a set of files uses against a limit.</summary>
    /// <param name="usage">The number of files and the bytes of their text.</param>
    /// <param name="fileOverheadBytes">The amount each file counts for its row.</param>
    /// <returns>The bytes of the text, and the row amount for each file.</returns>
    internal static long Used(AgentFileTreeUsage usage, long fileOverheadBytes)
        => usage.Bytes + (usage.Files * fileOverheadBytes);
}
