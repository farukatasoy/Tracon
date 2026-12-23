using System.Text;
using Microsoft.Agents.AI;

namespace Tracon;

/// <summary>
/// Reads, lists, measures and deletes a directory of any <see cref="AgentFileStore"/> by walking it file by file.
/// </summary>
/// <remarks>
/// The fallback for a store that does not implement <see cref="IAgentFileTree"/>: the in-memory store, and a
/// store the host brings. It reads every file to measure it, so a store that holds many large files
/// pays for it; the SQL stores answer with one query instead. The tenant is part of every path, so the
/// walk does not need the tenant argument.
/// </remarks>
// MAAI001: AgentFileStore is marked "evaluation purposes only" - the rationale is the same as in
// AgentDefinitionCompiler.Memory.cs.
#pragma warning disable MAAI001
internal sealed class GenericAgentFileTree(AgentFileStore store) : IAgentFileTree
{
    /// <inheritdoc />
    public async ValueTask<AgentFileTreeUsage> MeasureAsync(string tenantId, string directory, CancellationToken cancellationToken)
    {
        var files = 0;
        var bytes = 0L;

        foreach (var entry in await ReadAsync(tenantId, directory, cancellationToken).ConfigureAwait(false))
        {
            files++;
            bytes += Encoding.UTF8.GetByteCount(entry.Content);
        }

        return new AgentFileTreeUsage(files, bytes);
    }

    /// <inheritdoc />
    public async ValueTask<int> CountAsync(string tenantId, string directory, CancellationToken cancellationToken)
        => (await ListFilesAsync(directory, string.Empty, cancellationToken).ConfigureAwait(false)).Count;

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentFileTreeEntry>> ReadAsync(string tenantId, string directory, CancellationToken cancellationToken)
    {
        var entries = new List<AgentFileTreeEntry>();

        foreach (var relative in await ListFilesAsync(directory, string.Empty, cancellationToken).ConfigureAwait(false))
        {
            // A file can go between the listing and the read; a missing file has nothing to report.
            if (await store.ReadAsync(directory + "/" + relative, cancellationToken).ConfigureAwait(false) is { } content)
            {
                entries.Add(new AgentFileTreeEntry(relative, content));
            }
        }

        return entries;
    }

    /// <inheritdoc />
    /// <remarks>It reads every file to size it. The store keeps no change time, so none is given.</remarks>
    public async ValueTask<IReadOnlyList<AgentFileTreeItem>> ListAsync(string tenantId, string directory, CancellationToken cancellationToken)
        => [.. (await ReadAsync(tenantId, directory, cancellationToken).ConfigureAwait(false))
            .Select(static entry => new AgentFileTreeItem(entry.Path, Encoding.UTF8.GetByteCount(entry.Content), UpdatedAt: null))];

    /// <inheritdoc />
    public async ValueTask<string?> ReadFileAsync(string tenantId, string path, CancellationToken cancellationToken)
        => await store.ReadAsync(path, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async ValueTask<int> DeleteAsync(string tenantId, string directory, CancellationToken cancellationToken)
    {
        var deleted = 0;

        foreach (var relative in await ListFilesAsync(directory, string.Empty, cancellationToken).ConfigureAwait(false))
        {
            if (await store.DeleteAsync(directory + "/" + relative, cancellationToken).ConfigureAwait(false))
            {
                deleted++;
            }
        }

        return deleted;
    }

    /// <summary>
    /// Answers whether the store lists a directory of the tenant under exactly this tenant and this name.
    /// </summary>
    /// <param name="tenantId">The tenant, as the tenant context gives it.</param>
    /// <param name="name">The directory below the tenant.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="true"/> when both names are listed exactly as given.</returns>
    /// <remarks>
    /// A disk can open one directory under several spellings (letter case, Unicode form, a trailing dot). The names it
    /// lists are the ones it keeps, so a spelling it does not list is one nobody wrote.
    /// </remarks>
    internal async ValueTask<bool> ListsDirectoryAsync(string tenantId, string name, CancellationToken cancellationToken)
        => await ListsAsync(string.Empty, tenantId, cancellationToken).ConfigureAwait(false)
            && await ListsAsync(tenantId, name, cancellationToken).ConfigureAwait(false);

    private async Task<bool> ListsAsync(string parent, string directory, CancellationToken cancellationToken)
        => (await store.ListChildrenAsync(parent, cancellationToken).ConfigureAwait(false))
            .Any(entry => string.Equals(entry.Type, "directory", StringComparison.Ordinal)
                          && string.Equals(entry.Name, directory, StringComparison.Ordinal));

    /// <summary>Lists the path of every file below a directory, relative to <paramref name="root"/>.</summary>
    private async Task<List<string>> ListFilesAsync(string root, string below, CancellationToken cancellationToken)
    {
        var files = new List<string>();
        var current = below.Length == 0 ? root : root + "/" + below;

        foreach (var entry in await store.ListChildrenAsync(current, cancellationToken).ConfigureAwait(false))
        {
            var relative = below.Length == 0 ? entry.Name : below + "/" + entry.Name;

            if (string.Equals(entry.Type, "directory", StringComparison.Ordinal))
            {
                files.AddRange(await ListFilesAsync(root, relative, cancellationToken).ConfigureAwait(false));
            }
            else
            {
                files.Add(relative);
            }
        }

        return files;
    }
}
#pragma warning restore MAAI001
