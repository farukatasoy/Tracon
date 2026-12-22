using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

namespace Tracon;

/// <summary>
/// The skills of one tenant's server over one connection: the list, kept for
/// <see cref="TraconMcpOptions.RefreshInterval"/>, and the verified reads of a skill's files.
/// </summary>
/// <remarks>
/// Every request is limited by <see cref="TraconMcpOptions.ConnectionTimeout"/> on the host's clock. A file is
/// accepted only when the server declared it and its size and SHA-256 digest match the declaration.
/// </remarks>
internal sealed class McpSkillServer
{
    private readonly IMcpSkillTransport _transport;
    private readonly Func<TraconMcpOptions> _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;

    private readonly Lock _listSync = new();
    private IReadOnlyList<McpSkillManifest>? _listed;
    private DateTimeOffset _listedAt;
    private Task<IReadOnlyList<McpSkillManifest>>? _listing;

    // The last failed read, kept for one request limit so that the runs after it do not each wait for a server that
    // does not answer.
    private Task<IReadOnlyList<McpSkillManifest>>? _failed;
    private DateTimeOffset _failedAt;

    // The description of each pinned SKILL.md already read and verified, by digest: the digest names the content,
    // so an entry never goes stale. Its size is bounded by the pins the definitions name.
    private readonly ConcurrentDictionary<string, string> _pinnedDescriptions = new(StringComparer.Ordinal);

    /// <summary>Creates the server view.</summary>
    /// <param name="name">The server name.</param>
    /// <param name="transport">The extension requests.</param>
    /// <param name="options">The current MCP options.</param>
    /// <param name="timeProvider">The clock of the list's age and of the request limits.</param>
    /// <param name="logger">Where a dropped skill is reported.</param>
    public McpSkillServer(
        string name,
        IMcpSkillTransport transport,
        Func<TraconMcpOptions> options,
        TimeProvider timeProvider,
        ILogger logger)
    {
        Name = name;
        _transport = transport;
        _options = options;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <summary>Gets the server name.</summary>
    public string Name { get; }

    /// <summary>Gets whether the server declared the Skills extension.</summary>
    public bool SupportsSkills => _transport.SupportsSkills;

    /// <summary>
    /// Gets the server's skills, at most <see cref="TraconMcpOptions.MaxSkillsPerServer"/> of them, read again once
    /// <see cref="TraconMcpOptions.RefreshInterval"/> has passed since the last successful read.
    /// </summary>
    /// <remarks>
    /// Concurrent callers share one read, limited by <see cref="TraconMcpOptions.ConnectionTimeout"/>; a caller
    /// that is cancelled stops waiting for it. A failed read is kept for one such limit, or for the refresh
    /// interval when that is shorter, and fails each caller in that time at once.
    /// </remarks>
    public async ValueTask<IReadOnlyList<McpSkillManifest>> ListAsync(CancellationToken cancellationToken)
    {
        Task<IReadOnlyList<McpSkillManifest>> listing;

        lock (_listSync)
        {
            var options = _options();

            var now = _timeProvider.GetUtcNow();

            if (_listed is { } cached && now - _listedAt < options.RefreshInterval)
            {
                return cached;
            }

            if (_failed is not null && now - _failedAt >= Min(options.ConnectionTimeout, options.RefreshInterval))
            {
                _failed = null;
            }

            if (_failed is null && _listing is null)
            {
                _listing = ReadAndKeepAsync(options);

                // Observed even when every caller has stopped waiting.
                _ = _listing.ContinueWith(
                    static read => _ = read.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            listing = _failed ?? _listing!;
        }

        return await listing.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<McpSkillManifest>> ReadAndKeepAsync(TraconMcpOptions options)
    {
        // Leaves the caller's lock before anything else runs, so the finally below cannot clear the field before
        // it is assigned.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

        var succeeded = false;

        try
        {
            using var limit = new CancellationTokenSource(options.ConnectionTimeout, _timeProvider);

            var listed = await ReadListAsync(options.MaxSkillsPerServer, limit.Token).ConfigureAwait(false);

            lock (_listSync)
            {
                _listed = listed;
                _listedAt = _timeProvider.GetUtcNow();
            }

            succeeded = true;

            return listed;
        }
        finally
        {
            lock (_listSync)
            {
                if (!succeeded)
                {
                    _failed = _listing;
                    _failedAt = _timeProvider.GetUtcNow();
                }

                _listing = null;
            }
        }
    }

    /// <summary>Drops the kept list and the kept failure, so the next caller reads the server again.</summary>
    /// <remarks>Each tool refresh of the connection calls it.</remarks>
    public void Invalidate()
    {
        lock (_listSync)
        {
            _listed = null;
            _failed = null;
        }
    }

    private static TimeSpan Min(TimeSpan first, TimeSpan second) => first < second ? first : second;

    /// <summary>Reads one skill's current manifest with <c>skills/get</c>.</summary>
    /// <exception cref="McpSkillRejectedException">The server answered with another skill's manifest.</exception>
    public async ValueTask<McpSkillManifest> GetAsync(string uri, CancellationToken cancellationToken)
    {
        using var limit = new CancellationTokenSource(_options().ConnectionTimeout, _timeProvider);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);

        var manifest = await _transport.GetAsync(uri, timeout.Token).ConfigureAwait(false);

        return string.Equals(manifest.Uri, uri, StringComparison.Ordinal)
            ? manifest
            : throw new McpSkillRejectedException("the server answered skills/get with another skill");
    }

    /// <summary>Reads one declared file and checks it against its manifest entry.</summary>
    /// <returns>The verified contents: text or a blob.</returns>
    /// <exception cref="McpSkillRejectedException">
    /// The declared size is over <see cref="TraconMcpOptions.MaxResourceBytesPerResource"/> (the file is not read),
    /// or what the server returned does not match the declared size and digest.
    /// </exception>
    public async ValueTask<ResourceContents> ReadVerifiedAsync(McpSkillFile file, CancellationToken cancellationToken)
    {
        RequireWithinLimit(file);

        var options = _options();

        using var limit = new CancellationTokenSource(options.ConnectionTimeout, _timeProvider);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);

        var contents = await _transport.ReadAsync(file.Uri, timeout.Token).ConfigureAwait(false);

        // One file was asked for. Anything else would have to be checked too, and is not what the manifest declares.
        if (contents is not [var content])
        {
            throw new McpSkillRejectedException("resources/read did not return exactly the requested file");
        }

        try
        {
            McpSkillProtocol.Verify(file, content);
        }
        catch (InvalidDataException exception)
        {
            throw new McpSkillRejectedException("a file does not match the digest the server declared", exception);
        }

        return content;
    }

    /// <summary>
    /// The description a pinned <c>SKILL.md</c> states, read and verified once per content.
    /// </summary>
    /// <param name="digest">The declared digest of the file.</param>
    /// <param name="read">Reads and verifies the file, and returns its description.</param>
    public async ValueTask<string> PinnedDescriptionAsync(string digest, Func<ValueTask<string>> read)
    {
        if (_pinnedDescriptions.TryGetValue(digest, out var cached))
        {
            return cached;
        }

        var description = await read().ConfigureAwait(false);
        _pinnedDescriptions[digest] = description;

        return description;
    }

    /// <summary>Refuses a declared file over <see cref="TraconMcpOptions.MaxResourceBytesPerResource"/>.</summary>
    /// <remarks>A file is refused, not cut: a cut file no longer matches its digest.</remarks>
    /// <exception cref="McpSkillRejectedException">The declared size is over the limit.</exception>
    public void RequireWithinLimit(McpSkillFile file)
    {
        var limit = _options().MaxResourceBytesPerResource;

        if (file.Size > limit)
        {
            throw new McpSkillRejectedException(string.Create(
                CultureInfo.InvariantCulture,
                $"a file is {file.Size} bytes, over the limit of {limit} (Tracon:Mcp:MaxResourceBytesPerResource)"));
        }
    }

    // The pages are read one at a time, as McpPaging does for tools: the read stops at the first skill past the
    // limit, so a server that keeps handing out a cursor does not fill memory.
    private async ValueTask<IReadOnlyList<McpSkillManifest>> ReadListAsync(int limit, CancellationToken cancellationToken)
    {
        var skills = new List<McpSkillManifest>();
        var unreadable = 0;
        string? cursor = null;

        do
        {
            var page = await _transport.ListPageAsync(cursor, cancellationToken).ConfigureAwait(false);

            // One entry that breaks the specification costs that entry and not the server's other skills. It counts against the
            // limit, so a server that lists only broken entries does not keep the read going.
            foreach (var problem in page.Unreadable)
            {
                unreadable++;
                _logger.LogWarning(
                    "MCP server '{ServerName}' lists a skill that cannot be read, so it is not offered: {Problem}",
                    Name,
                    problem);
            }

            foreach (var skill in page.Skills)
            {
                if (skills.Count + unreadable >= limit)
                {
                    _logger.LogWarning(
                        "MCP server '{ServerName}' publishes more than {Limit} skills; the excess is being dropped. " +
                        "The limit is changed with Tracon:Mcp:MaxSkillsPerServer.",
                        Name,
                        limit);

                    return skills;
                }

                skills.Add(skill);
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null && skills.Count + unreadable <= limit);

        return skills;
    }
}

/// <summary>A skill, or a file of one, was refused because it did not pass a check.</summary>
/// <remarks>Each refusal of a skill a definition names is written to the audit trail as <c>mcp.skill.rejected</c>.</remarks>
internal sealed class McpSkillRejectedException : InvalidOperationException
{
    public McpSkillRejectedException()
    {
    }

    public McpSkillRejectedException(string message)
        : base(message)
    {
    }

    public McpSkillRejectedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
