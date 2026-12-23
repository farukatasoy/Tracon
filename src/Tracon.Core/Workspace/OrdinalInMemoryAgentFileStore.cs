using System.Collections.Concurrent;
using System.Text;
using Microsoft.Agents.AI;

namespace Tracon;

/// <summary>
/// The default <see cref="AgentFileStore"/>: files in process memory, under paths that are compared as they are written.
/// </summary>
/// <remarks>
/// <para>
/// The in-memory store of the Microsoft Agent Framework compares paths without regard to letter case. The directory of
/// an agent is its name, so two agents named <c>support</c> and <c>Support</c> read and overwrote each other's files
/// there. This one keeps them apart, as the SQL stores do. A path is otherwise read the same way: relative, with
/// <c>\</c> as <c>/</c>, without empty segments, and never with a <c>.</c> or <c>..</c> segment.
/// </para>
/// <para>
/// A search uses the framework's own search over <see cref="ListChildrenAsync"/> and <see cref="ReadAsync(string, CancellationToken)"/>.
/// Everything is lost when the process ends; a SQL provider replaces this store.
/// </para>
/// </remarks>
// MAAI001: AgentFileStore is marked "evaluation purposes only" - the rationale is the same as in
// AgentDefinitionCompiler.Memory.cs.
#pragma warning disable MAAI001
internal sealed class OrdinalInMemoryAgentFileStore(TimeProvider? timeProvider = null) : AgentFileStore, IAgentFileTree
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, StoredFile> _files = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public override Task WriteAsync(string path, string content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        cancellationToken.ThrowIfCancellationRequested();

        _files[NormalizeFile(path)] = new StoredFile(content, _clock.GetUtcNow());

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override Task<string?> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(_files.TryGetValue(NormalizeFile(path), out var file) ? file.Content : null);
    }

    /// <inheritdoc />
    public override Task<bool> DeleteAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(_files.TryRemove(NormalizeFile(path), out _));
    }

    /// <inheritdoc />
    public override Task<bool> FileExistsAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(_files.ContainsKey(NormalizeFile(path)));
    }

    /// <inheritdoc />
    /// <remarks>A directory is not stored: it is what the paths of the files below it say.</remarks>
    public override Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <inheritdoc />
    public override Task<IReadOnlyList<FileStoreEntry>> ListChildrenAsync(string directory, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var directories = new SortedSet<string>(StringComparer.Ordinal);
        var files = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var (relative, _) in Below(directory))
        {
            var slash = relative.IndexOf('/', StringComparison.Ordinal);

            _ = slash < 0 ? files.Add(relative) : directories.Add(relative[..slash]);
        }

        return Task.FromResult<IReadOnlyList<FileStoreEntry>>(
        [
            .. directories.Select(static name => new FileStoreEntry(name, "directory")),
            .. files.Select(static name => new FileStoreEntry(name, "file")),
        ]);
    }

    /// <inheritdoc />
    public ValueTask<AgentFileTreeUsage> MeasureAsync(string tenantId, string directory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var files = 0;
        var bytes = 0L;

        foreach (var (_, file) in Below(directory))
        {
            files++;
            bytes += Encoding.UTF8.GetByteCount(file.Content);
        }

        return new ValueTask<AgentFileTreeUsage>(new AgentFileTreeUsage(files, bytes));
    }

    /// <inheritdoc />
    public ValueTask<int> CountAsync(string tenantId, string directory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return new ValueTask<int>(Below(directory).Count());
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AgentFileTreeEntry>> ReadAsync(string tenantId, string directory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return new ValueTask<IReadOnlyList<AgentFileTreeEntry>>(
            [.. Below(directory).Select(static entry => new AgentFileTreeEntry(entry.Relative, entry.File.Content))]);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AgentFileTreeItem>> ListAsync(string tenantId, string directory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return new ValueTask<IReadOnlyList<AgentFileTreeItem>>(
            [.. Below(directory).Select(static entry => new AgentFileTreeItem(
                entry.Relative,
                Encoding.UTF8.GetByteCount(entry.File.Content),
                entry.File.UpdatedAt))]);
    }

    /// <inheritdoc />
    public async ValueTask<string?> ReadFileAsync(string tenantId, string path, CancellationToken cancellationToken)
        => await ReadAsync(path, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public ValueTask<int> DeleteAsync(string tenantId, string directory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var root = Prefix(directory);

        return new ValueTask<int>(_files.Keys.Count(path =>
            path.StartsWith(root, StringComparison.Ordinal) && _files.TryRemove(path, out _)));
    }

    private IEnumerable<(string Relative, StoredFile File)> Below(string directory)
    {
        var root = Prefix(directory);

        return _files
            .Where(entry => entry.Key.StartsWith(root, StringComparison.Ordinal))
            .Select(entry => (entry.Key[root.Length..], entry.Value));
    }

    private static string Prefix(string directory)
    {
        var normalized = Normalize(directory);

        return normalized.Length == 0 ? string.Empty : normalized + "/";
    }

    private static string NormalizeFile(string path)
    {
        var normalized = Normalize(path);

        return normalized.Length > 0
            ? normalized
            : throw new ArgumentException("A file path must not be empty.", nameof(path));
    }

    private static string Normalize(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        if (path.Length > 0 && path[0] is '/' or '\\')
        {
            throw new ArgumentException($"Invalid path: '{path}'. A path is relative and does not start with '/' or '\\'.", nameof(path));
        }

        var segments = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);

        return segments.Any(static segment => segment is "." or "..")
            ? throw new ArgumentException($"Invalid path: '{path}'. A path has no '.' or '..' segment.", nameof(path))
            : string.Join('/', segments);
    }

    private sealed record StoredFile(string Content, DateTimeOffset UpdatedAt);
}
#pragma warning restore MAAI001
