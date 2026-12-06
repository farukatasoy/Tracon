using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Agents.AI;

namespace Tracon;

/// <summary>
/// The persistent, PostgreSQL-backed implementation of <see cref="AgentFileStore"/>.
/// </summary>
/// <remarks>
/// <para>
/// <c>FileMemoryProvider</c> and <c>TextSearchProvider</c> resolve to this type
/// when it is registered, without code changes.
/// </para>
/// <para>
/// The tenant is injected directly from <see cref="ITenantContext"/>. The
/// interface has no parameter for the agent name; it is read from the current
/// run's ambient scope (<see cref="TraconRunContext"/>). Because of this,
/// the file store can only be used within a run — calling it outside
/// <c>RunRecordingAgent</c> throws an explicit error.
/// </para>
/// <para>
/// It also implements <see cref="IAgentFileTree"/>: the session workspace is measured, read and
/// erased by tenant and path prefix, with no agent and no run, because an erasure of a session runs outside
/// any run.
/// </para>
/// </remarks>
#pragma warning disable MAAI001 // AgentFileStore and its derivatives are "evaluation purposes only" — same rationale as AgentDefinitionCompiler.
internal sealed class SqlAgentFileStore : AgentFileStore, IAgentFileTree
{
    private readonly SqlStoreContext _context;
    private readonly SqlQueriesBase _sql;
    private readonly ITenantContext _tenantContext;

    /// <summary>Creates a new persistent file store.</summary>
    /// <param name="context">The store context.</param>
    /// <param name="tenantContext">The tenant context.</param>
    /// <exception cref="ArgumentNullException">One of the dependencies is <see langword="null"/>.</exception>
    public SqlAgentFileStore(
        SqlStoreContext context,
        ITenantContext tenantContext)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(tenantContext);

        _context = context;
        _sql = context.Sql;
        _tenantContext = tenantContext;
    }

    /// <summary>The gateway for provider-specific behaviors.</summary>
    private SqlDialect Dialect => _context.Dialect;

    /// <inheritdoc />
    public override async Task<string?> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        return await _context.ExecuteStatementAsync(
            _sql.SelectAgentFile,
            command =>
            {
                DbHelpers.AddTenant(command, _tenantContext.TenantId);
                DbHelpers.Add(command, "agent_name", RequireAgentName());
                DbHelpers.Add(command, "path", NormalizePath(path));
            },
            (command, token) => DbHelpers.ReadSingleAsync(command, reader => ProtectedValue.Read(_context, reader.GetString(0))!, token),
            cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override async Task WriteAsync(string path, string content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);

        var now = DateTimeOffset.UtcNow;
        var stored = ProtectedValue.Write(_context, ProtectedColumn.AgentFileContent, content)!;

        // The size is the UTF-8 bytes of the text a read gives back, taken here once so that a measure never reads
        // the content: ciphertext when protection is on, the text with each NUL replaced (as every text column keeps
        // it) when it is off.
        var size = Encoding.UTF8.GetByteCount(ReferenceEquals(stored, content) ? SqlText.WithoutNul(content)! : content);

        await _context.ExecuteUpsertAsync(
            _sql.UpsertAgentFile,
            command =>
            {
                DbHelpers.Add(command, "id", TraconId.NewId(now));
                DbHelpers.AddTenant(command, _tenantContext.TenantId);
                DbHelpers.Add(command, "agent_name", RequireAgentName());
                DbHelpers.Add(command, "path", NormalizePath(path));
                DbHelpers.Add(command, "content", stored);
                Dialect.AddInt64(command, "content_bytes", size);
                Dialect.AddTimestamp(command, "now", now);
            },
            (command, token) => DbHelpers.ExecuteAsync(command, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override async Task<bool> DeleteAsync(string path, CancellationToken cancellationToken = default)
    {
        return await _context.ExecuteStatementAsync(
            _sql.DeleteAgentFile,
            command =>
            {
                DbHelpers.AddTenant(command, _tenantContext.TenantId);
                DbHelpers.Add(command, "agent_name", RequireAgentName());
                DbHelpers.Add(command, "path", NormalizePath(path));
            },
            DbHelpers.ExecuteAsync,
            cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <inheritdoc />
    public override async Task<bool> FileExistsAsync(string path, CancellationToken cancellationToken = default)
    {
        return await _context.ExecuteStatementAsync(
            _sql.SelectAgentFile,
            command =>
            {
                DbHelpers.AddTenant(command, _tenantContext.TenantId);
                DbHelpers.Add(command, "agent_name", RequireAgentName());
                DbHelpers.Add(command, "path", NormalizePath(path));
            },
            (command, token) => DbHelpers.ReadSingleAsync(command, static reader => reader.GetString(0), token),
            cancellationToken)
            .ConfigureAwait(false) is not null;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Directories are not stored as separate rows; the path hierarchy is derived
    /// from the paths of stored files (see migration 0006 comment). "Creating" a
    /// directory is therefore a no-op with no persistent effect.
    /// </remarks>
    public override Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <inheritdoc />
    /// <remarks>
    /// Files UNDER the directory are narrowed by a prefix filter in SQL; cost is
    /// driven by the row count under this directory, not by the store's total
    /// file count.
    /// </remarks>
    public override async Task<IReadOnlyList<FileStoreEntry>> ListChildrenAsync(
        string directory,
        CancellationToken cancellationToken = default)
    {
        var prefix = NormalizeDirectory(directory);
        var files = await LoadFilteredAsync(
            prefix,
            deepLike: null,
            nameLike: null,
            regexPattern: null,
            cancellationToken).ConfigureAwait(false);

        var children = new Dictionary<string, bool>(StringComparer.Ordinal);

        foreach (var (path, _) in files)
        {
            var remainder = path[prefix.Length..];
            var slash = remainder.IndexOf('/');
            var name = slash < 0 ? remainder : remainder[..slash];

            if (name.Length == 0)
            {
                continue;
            }

            children[name] = slash >= 0;
        }

        return children
            .Select(static pair => new FileStoreEntry(pair.Key, pair.Value ? "directory" : "file"))
            .OrderBy(static entry => entry.Name, StringComparer.Ordinal)
            .ToArray();
    }

    /// <inheritdoc />
    /// <remarks>
    /// The prefix, depth limit (
    /// <paramref name="recursive"/>
    /// ), and
    /// <paramref name="globPattern"/>
    /// are pushed down to SQL; <c>LoadAllAsync</c> is no longer called. PostgreSQL
    /// additionally pushes
    /// <paramref name="regexPattern"/>
    /// down as a pre-filter via the <c>~</c> operator — the final match is still ALWAYS
    /// done here with .NET <see cref="Regex"/>, so behavior does not change. If the
    /// pattern sent to the server is invalid in PostgreSQL's ARE syntax
    /// (e.g.NET-specific named groups), <see cref="SqlDialect.IsInvalidRegexError"/>
    /// catches this and the query is re-run WITHOUT the pre-filter.
    /// </remarks>
    public override async Task<IReadOnlyList<FileSearchResult>> SearchAsync(
        string directory,
        string regexPattern,
        string? globPattern = null,
        bool recursive = false,
        CancellationToken cancellationToken = default)
    {
        var prefix = NormalizeDirectory(directory);
        var deepLike = recursive ? null : EscapeLikeLiteral(prefix) + "%/%";
        var nameLike = string.IsNullOrEmpty(globPattern) ? null : EscapeLikeLiteral(prefix) + TranslateGlobToLike(globPattern);

        List<(string Path, string Content)> files;

        // 🚨 With content protection on, the server-side `~` prefilter would
        // compare its pattern against CIPHERTEXT and never match; sending it
        // anyway would make every search pay for a round trip that always
        // falls back. Skip it outright instead of relying on
        // IsInvalidRegexError, which only catches a pattern PostgreSQL's ARE
        // syntax rejects, not one that is merely comparing against the wrong bytes.
        if (_context.ProtectedColumns.Contains(ProtectedColumn.AgentFileContent))
        {
            files = await LoadFilteredAsync(prefix, deepLike, nameLike, regexPattern: null, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            try
            {
                files = await LoadFilteredAsync(prefix, deepLike, nameLike, regexPattern, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (DbException ex) when (Dialect.IsInvalidRegexError(ex))
            {
                files = await LoadFilteredAsync(prefix, deepLike, nameLike, regexPattern: null, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        var regex = new Regex(regexPattern, RegexOptions.None, TimeSpan.FromSeconds(2));
        var results = new List<FileSearchResult>();

        foreach (var (path, content) in files)
        {
            var matches = CollectMatches(regex, content);

            if (matches.Count > 0)
            {
                results.Add(new FileSearchResult
                {
                    FileName = path,
                    MatchingLines = matches,
                    Snippet = matches[0].Line,
                });
            }
        }

        return results;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The size of a file is the UTF-8 bytes of its text, kept in a column the write fills. A file written before the
    /// column existed has no size yet: the first measure of its directory reads and decrypts those files, records
    /// their size, and then measures. A later measure is one query that the index on the tenant and the path answers.
    /// </remarks>
    public async ValueTask<AgentFileTreeUsage> MeasureAsync(string tenantId, string directory, CancellationToken cancellationToken)
    {
        var prefixLike = TreePrefixLike(directory);
        var usage = await ReadUsageAsync(tenantId, prefixLike, cancellationToken).ConfigureAwait(false);

        if (usage.Unsized == 0)
        {
            return new AgentFileTreeUsage(usage.Files, usage.Bytes);
        }

        await SizeUnsizedFilesAsync(tenantId, prefixLike, cancellationToken).ConfigureAwait(false);
        usage = await ReadUsageAsync(tenantId, prefixLike, cancellationToken).ConfigureAwait(false);

        return new AgentFileTreeUsage(usage.Files, usage.Bytes);
    }

    /// <inheritdoc />
    /// <remarks>It reads neither the content nor the size, and writes nothing.</remarks>
    public async ValueTask<int> CountAsync(string tenantId, string directory, CancellationToken cancellationToken)
        => (await ReadUsageAsync(tenantId, TreePrefixLike(directory), cancellationToken).ConfigureAwait(false)).Files;

    /// <summary>
    /// Records the size of one file whose size is not known yet. A file that has a size keeps it: a write that came
    /// after the content was read has recorded the size of the newer content.
    /// </summary>
    /// <param name="tenantId">The tenant that owns the file.</param>
    /// <param name="agentName">The agent the file belongs to.</param>
    /// <param name="path">The path as the store keeps it.</param>
    /// <param name="contentBytes">The UTF-8 bytes of the text that was read.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="true"/> when the size was recorded; <see langword="false"/> when the file had one, or is gone.</returns>
    internal async ValueTask<bool> RecordSizeAsync(string tenantId, string agentName, string path, long contentBytes, CancellationToken cancellationToken)
        => await _context.ExecuteStatementAsync(
            _sql.UpdateAgentFileContentBytes,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
                DbHelpers.Add(command, "agent_name", agentName);
                DbHelpers.Add(command, "path", path);
                Dialect.AddInt64(command, "content_bytes", contentBytes);
            },
            DbHelpers.ExecuteAsync,
            cancellationToken).ConfigureAwait(false) > 0;

    /// <summary>Counts the files under a prefix, adds up their size, and counts the files that have no size yet.</summary>
    private async ValueTask<(int Files, long Bytes, long Unsized)> ReadUsageAsync(string tenantId, string prefixLike, CancellationToken cancellationToken)
    {
        // An aggregate query returns exactly one row.
        var rows = await _context.ExecuteStatementAsync(
            _sql.SelectAgentFileTreeUsage,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
                Dialect.AddText(command, "prefix_like", prefixLike);
            },
            (command, token) => DbHelpers.ReadListAsync(command, static reader => (
                Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture),
                Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture),
                Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture)), token),
            cancellationToken).ConfigureAwait(false);

        return rows.Count == 0 ? default : rows[0];
    }

    /// <summary>
    /// Reads the files under a prefix that have no size yet, and records the size of each, one statement per file. A
    /// cancellation leaves the files sized so far with their right size; the next measure sizes the rest.
    /// </summary>
    private async ValueTask SizeUnsizedFilesAsync(string tenantId, string prefixLike, CancellationToken cancellationToken)
    {
        var unsized = await _context.ExecuteStatementAsync(
            _sql.SelectUnsizedAgentFileTree,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
                Dialect.AddText(command, "prefix_like", prefixLike);
            },
            (command, token) => DbHelpers.ReadListAsync(command, static reader => (Agent: reader.GetString(0), Path: reader.GetString(1), Stored: reader.GetString(2)), token),
            cancellationToken).ConfigureAwait(false);

        foreach (var file in unsized)
        {
            // The text, not what the column holds: with content protection on the column holds ciphertext.
            var text = ProtectedValue.Read(_context, file.Stored)!;

            await RecordSizeAsync(tenantId, file.Agent, file.Path, Encoding.UTF8.GetByteCount(text), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AgentFileTreeEntry>> ReadAsync(string tenantId, string directory, CancellationToken cancellationToken)
    {
        var prefix = NormalizeDirectory(directory);

        return await _context.ExecuteStatementAsync(
            _sql.SelectAgentFileTree,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
                Dialect.AddText(command, "prefix_like", TreePrefixLike(directory));
            },
            (command, token) => DbHelpers.ReadListAsync(command, reader => new AgentFileTreeEntry(reader.GetString(0)[prefix.Length..], ProtectedValue.Read(_context, reader.GetString(1))!), token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// It reads the size column, never the content. A file written before the column existed is sized first, the way
    /// <see cref="MeasureAsync"/> sizes it, so a listing and a measure of the same directory always add up alike.
    /// </remarks>
    public async ValueTask<IReadOnlyList<AgentFileTreeItem>> ListAsync(string tenantId, string directory, CancellationToken cancellationToken)
    {
        var prefixLike = TreePrefixLike(directory);
        var rows = await ReadItemsAsync(tenantId, directory, prefixLike, cancellationToken).ConfigureAwait(false);

        if (rows.TrueForAll(static row => row.Bytes is not null))
        {
            return [.. rows.Select(static row => new AgentFileTreeItem(row.Path, row.Bytes!.Value, row.UpdatedAt))];
        }

        await SizeUnsizedFilesAsync(tenantId, prefixLike, cancellationToken).ConfigureAwait(false);
        rows = await ReadItemsAsync(tenantId, directory, prefixLike, cancellationToken).ConfigureAwait(false);

        // A row still unsized was written by a writer older than the size column between the two reads; it counts as
        // empty until the next listing sizes it.
        return [.. rows.Select(static row => new AgentFileTreeItem(row.Path, row.Bytes ?? 0, row.UpdatedAt))];
    }

    /// <inheritdoc />
    public async ValueTask<string?> ReadFileAsync(string tenantId, string path, CancellationToken cancellationToken)
        => await _context.ExecuteStatementAsync(
            _sql.SelectAgentFileTreeFile,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
                DbHelpers.Add(command, "path", NormalizePath(path));
            },
            (command, token) => DbHelpers.ReadSingleAsync(command, reader => ProtectedValue.Read(_context, reader.GetString(0))!, token),
            cancellationToken).ConfigureAwait(false);

    private async ValueTask<List<(string Path, long? Bytes, DateTimeOffset UpdatedAt)>> ReadItemsAsync(
        string tenantId,
        string directory,
        string prefixLike,
        CancellationToken cancellationToken)
    {
        var prefix = NormalizeDirectory(directory);

        return await _context.ExecuteStatementAsync(
            _sql.SelectAgentFileTreeItems,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
                Dialect.AddText(command, "prefix_like", prefixLike);
            },
            (command, token) => DbHelpers.ReadListAsync(command, reader => (
                reader.GetString(0)[prefix.Length..],
                reader.IsDBNull(1) ? (long?)null : Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture),
                DbHelpers.GetTimestamp(reader, 2)), token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<int> DeleteAsync(string tenantId, string directory, CancellationToken cancellationToken)
    {
        return await _context.ExecuteStatementAsync(
            _sql.DeleteAgentFileTree,
            command =>
            {
                DbHelpers.AddTenant(command, tenantId);
                Dialect.AddText(command, "prefix_like", TreePrefixLike(directory));
            },
            DbHelpers.ExecuteAsync,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The <c>LIKE</c> pattern that matches every file below a directory. A directory is never empty here: an
    /// empty one would match every file of the tenant, and a delete would take file memory with it.
    /// </summary>
    private static string TreePrefixLike(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        return EscapeLikeLiteral(NormalizeDirectory(directory)) + "%";
    }

    private static List<FileSearchMatch> CollectMatches(Regex regex, string content)
    {
        var lines = content.Split('\n');
        var matches = new List<FileSearchMatch>();

        for (var i = 0; i < lines.Length; i++)
        {
            if (regex.IsMatch(lines[i]))
            {
                matches.Add(new FileSearchMatch { Line = lines[i], LineNumber = i + 1 });
            }
        }

        return matches;
    }

    /// <summary>
    /// Reads files narrowed by a prefix, an optional depth limit, an optional
    /// glob filter, and an optional regex pre-filter (effective only on
    /// PostgreSQL). <paramref name="deepLike"/> and <paramref name="nameLike"/>
    /// are built by the caller as full LIKE patterns that INCLUDE the prefix
    /// (see <see cref="SearchAsync"/>).
    /// </summary>
    private async ValueTask<List<(string Path, string Content)>> LoadFilteredAsync(
        string prefix,
        string? deepLike,
        string? nameLike,
        string? regexPattern,
        CancellationToken cancellationToken)
    {
        return await _context.ExecuteStatementAsync(
            _sql.SelectAgentFilesFiltered,
            command =>
            {
                DbHelpers.AddTenant(command, _tenantContext.TenantId);
                DbHelpers.Add(command, "agent_name", RequireAgentName());
                Dialect.AddText(command, "prefix_like", EscapeLikeLiteral(prefix) + "%");
                Dialect.AddText(command, "prefix_deep_like", deepLike);
                Dialect.AddText(command, "name_like", nameLike);
                Dialect.AddText(command, "regex_pattern", regexPattern);
            },
            (command, token) => DbHelpers.ReadListAsync(command, reader => (reader.GetString(0), ProtectedValue.Read(_context, reader.GetString(1))!), token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Escapes a string so it matches literally in a <c>LIKE</c> pattern.</summary>
    /// <remarks>
    /// The opening bracket is escaped for SQL Server, which reads <c>[abc]</c> as a character class; the other stores
    /// take the escaped bracket as the bracket itself.
    /// </remarks>
    private static string EscapeLikeLiteral(string text)
    {
        var builder = new StringBuilder(text.Length);

        foreach (var ch in text)
        {
            if (ch is '\\' or '%' or '_' or '[')
            {
                builder.Append('\\');
            }

            builder.Append(ch);
        }

        return builder.ToString();
    }

    /// <summary>
    /// Translates a glob pattern (<c>*</c>/<c>?</c>) into a <c>LIKE ... ESCAPE '\'</c> pattern.
    /// </summary>
    /// <remarks>
    /// <c>*</c> matches ANY sequence of characters, including <c>/</c>, just as
    /// in the original .NET regex-based matching (it can cross directory
    /// boundaries); <c>%</c> in <c>LIKE</c> carries the same behavior.
    /// </remarks>
    private static string TranslateGlobToLike(string globPattern)
    {
        var builder = new StringBuilder(globPattern.Length);

        foreach (var ch in globPattern)
        {
            if (ch == '*')
            {
                builder.Append('%');
            }
            else if (ch == '?')
            {
                builder.Append('_');
            }
            else if (ch is '\\' or '%' or '_' or '[')
            {
                builder.Append('\\').Append(ch);
            }
            else
            {
                builder.Append(ch);
            }
        }

        return builder.ToString();
    }

    private static string RequireAgentName()
        => TraconRunContext.Current?.AgentName
           ?? throw new TraconException(
               "Persistent file memory can only be used within an active run.");

    private static string NormalizePath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        var trimmed = path.Trim();
        var withLeadingSlash = trimmed.StartsWith('/') ? trimmed : "/" + trimmed;
        return withLeadingSlash.Length > 1 ? withLeadingSlash.TrimEnd('/') : withLeadingSlash;
    }

    private static string NormalizeDirectory(string directory)
    {
        var normalized = NormalizePath(directory);
        return normalized.EndsWith('/') ? normalized : normalized + "/";
    }

}
#pragma warning restore MAAI001
