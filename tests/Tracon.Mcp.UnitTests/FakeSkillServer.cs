using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;

namespace Tracon.Mcp.UnitTests;

/// <summary>
/// The requests of the Skills extension answered from memory, so a test can make a server say what an untrusted
/// one might: a manifest that changes between two reads, content that does not match its digest, an endless list.
/// </summary>
internal sealed class FakeSkillTransport : IMcpSkillTransport
{
    private readonly List<McpSkillManifest> _listed = [];
    private readonly Dictionary<string, McpSkillManifest> _current = new(StringComparer.Ordinal);
    private int _listCalls;
    private int _getCalls;

    public bool SupportsSkills { get; set; } = true;

    /// <summary>How many skills one page of <c>skills/list</c> holds.</summary>
    public int PageSize { get; set; } = int.MaxValue;

    /// <summary>Makes the list hand out the same page and a next cursor for ever.</summary>
    public bool Endless { get; set; }

    /// <summary>Runs before each page is answered.</summary>
    public Func<CancellationToken, Task>? BeforeList { get; set; }

    public int ListCalls => Volatile.Read(ref _listCalls);

    public int GetCalls => Volatile.Read(ref _getCalls);

    /// <summary>The URIs asked of <c>resources/read</c>, in order.</summary>
    public List<string> Reads { get; } = [];

    /// <summary>The contents each URI answers with.</summary>
    public Dictionary<string, ResourceContents> Files { get; } = new(StringComparer.Ordinal);

    /// <summary>Publishes a skill with a <c>SKILL.md</c> and the given text resources.</summary>
    public McpSkillManifest Publish(
        string name,
        string description = "Refund rules.",
        string? body = null,
        params (string Path, string Text)[] resources)
    {
        var manifest = Manifest(name, description, body, resources);
        Publish(manifest);

        return manifest;
    }

    /// <summary>Builds a skill's manifest and stores its files, without listing it.</summary>
    public McpSkillManifest Manifest(
        string name,
        string description = "Refund rules.",
        string? body = null,
        params (string Path, string Text)[] resources)
    {
        var uri = SkillUri(name);
        var markdown = body ?? $"---\nname: {name}\ndescription: {description}\n---\n\nFollow the rules of {name}.";
        var files = new List<McpSkillFile> { Text(uri, markdown) };

        foreach (var (path, text) in resources)
        {
            files.Add(Text(uri[..^"SKILL.md".Length] + path, text));
        }

        return new McpSkillManifest(uri, name, description, files);
    }

    /// <summary>Stores a text file and returns its manifest entry.</summary>
    public McpSkillFile Text(string uri, string text)
    {
        Files[uri] = new TextResourceContents { Uri = uri, MimeType = "text/markdown", Text = text };
        var bytes = Encoding.UTF8.GetBytes(text);

        return new McpSkillFile(uri, Digest(bytes), bytes.LongLength);
    }

    /// <summary>Lists a manifest as it is and answers <c>skills/get</c> with it.</summary>
    public void Publish(McpSkillManifest manifest)
    {
        _listed.Add(manifest);
        _current[manifest.Uri] = manifest;
    }

    /// <summary>Makes <c>skills/get</c> of the skill answer with another manifest than the list holds.</summary>
    public void Replace(McpSkillManifest manifest) => _current[manifest.Uri] = manifest;

    public static string SkillUri(string name) => $"skill://remote/{name}/SKILL.md";

    public static string Digest(byte[] bytes) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));

    public async ValueTask<McpSkillPage> ListPageAsync(string? cursor, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _listCalls);

        if (BeforeList is { } wait)
        {
            await wait(cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (Endless)
        {
            return new McpSkillPage([.. _listed], "again");
        }

        var start = cursor is null ? 0 : int.Parse(cursor, System.Globalization.CultureInfo.InvariantCulture);
        var page = _listed.Skip(start).Take(PageSize).ToList();
        var next = start + page.Count;

        return new McpSkillPage(page, next < _listed.Count ? next.ToString(System.Globalization.CultureInfo.InvariantCulture) : null);
    }

    public ValueTask<McpSkillManifest> GetAsync(string uri, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _getCalls);

        return ValueTask.FromResult(_current[uri]);
    }

    public ValueTask<IList<ResourceContents>> ReadAsync(string uri, CancellationToken cancellationToken)
    {
        lock (Reads)
        {
            Reads.Add(uri);
        }

        return ValueTask.FromResult<IList<ResourceContents>>([Files[uri]]);
    }
}

/// <summary>One server view over a fake transport, with the audit entries a refusal writes.</summary>
internal sealed class FakeSkillServerRig
{
    public FakeSkillServerRig(TraconMcpOptions? options = null)
    {
        Options = options ?? new TraconMcpOptions();
        Server = new McpSkillServer("remote", Transport, () => Options, Clock, NullLogger.Instance);
        Audit = new McpSkillAudit(Log, new NoActor(), NullLogger.Instance, timeProvider: Clock);
    }

    public FakeSkillTransport Transport { get; } = new();

    public ManualClock Clock { get; } = new();

    public TraconMcpOptions Options { get; }

    public McpSkillServer Server { get; }

    public McpSkillAudit Audit { get; }

    public CapturingAuditLog Log { get; } = new();

    public McpSkillsSource Source(params McpSkillReference[] references)
        => new(references, static () => "default", (_, server) => string.Equals(server, "remote", StringComparison.Ordinal) ? Server : null, Audit, NullLogger.Instance);

    internal sealed class CapturingAuditLog : IAuditLog
    {
        private readonly List<AuditEntry> _entries = [];

        public IReadOnlyList<AuditEntry> Rejections
        {
            get
            {
                lock (_entries)
                {
                    return [.. _entries.Where(static entry => string.Equals(entry.Action, "mcp.skill.rejected", StringComparison.Ordinal))];
                }
            }
        }

        public ValueTask WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default)
        {
            lock (_entries)
            {
                _entries.Add(entry);
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask<IReadOnlyList<AuditEntry>> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<AuditChainVerification> VerifyChainAsync(AuditChainQuery query, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class NoActor : IAuditActorResolver
    {
        public string? Resolve() => null;
    }
}
