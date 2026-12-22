using System.Globalization;
using Microsoft.Agents.AI;
using ModelContextProtocol.Protocol;

namespace Tracon;

/// <summary>
/// A skill of a remote MCP server: only its name and description are known when the list is built; its
/// <c>SKILL.md</c> and resources are read when the model asks for them.
/// </summary>
/// <remarks>
/// <para>
/// Each file is read only when the current manifest (<c>skills/get</c>) declares it, and is handed to the model
/// only when its size and SHA-256 digest match that declaration. With a content pin the declared
/// <c>SKILL.md</c> digest must equal the pin, so a skill that changed on the server is not loaded. A dynamic
/// skill, which declares no digest, is never loaded.
/// </para>
/// <para>
/// The content is the <c>SKILL.md</c> text as the server sent it, byte for byte. No script is offered: a
/// <c>scripts/</c> file is a text resource like any other. The frontmatter's <c>allowed-tools</c> is ignored.
/// </para>
/// </remarks>
internal sealed class McpRemoteSkill : McpSkill
{
    private const string SkillFileName = "SKILL.md";

    // One skill's instructions and references: no published skill comes near it, and each declared file is matched by
    // name on every resource read.
    private const int MaxFiles = 256;

    private readonly McpSkillServer _server;
    private readonly McpSkillReference _reference;
    private readonly string _skillUri;
    private readonly AgentSkillFrontmatter _frontmatter;
    private readonly Func<string, CancellationToken, ValueTask> _reject;
    private McpSkillManifest? _manifest;

    public McpRemoteSkill(
        McpSkillServer server,
        McpSkillReference reference,
        string skillUri,
        AgentSkillFrontmatter frontmatter,
        Func<string, CancellationToken, ValueTask> reject)
    {
        _server = server;
        _reference = reference;
        _skillUri = skillUri;
        _frontmatter = frontmatter;
        _reject = reject;
    }

    /// <inheritdoc />
    public override string Server => _server.Name;

    /// <inheritdoc />
    public override AgentSkillFrontmatter Frontmatter => _frontmatter;

    /// <inheritdoc />
    public override async ValueTask<string> GetContentAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var manifest = await ManifestAsync(cancellationToken).ConfigureAwait(false);

            return await ReadSkillFileAsync(_server, manifest, _reference, cancellationToken).ConfigureAwait(false);
        }
        catch (McpSkillRejectedException exception)
        {
            await _reject(exception.Message, cancellationToken).ConfigureAwait(false);

            throw;
        }
    }

    /// <inheritdoc />
    public override async ValueTask<AgentSkillResource?> GetResourceAsync(string name, CancellationToken cancellationToken = default)
    {
        McpSkillManifest manifest;

        try
        {
            manifest = await ManifestAsync(cancellationToken).ConfigureAwait(false);
            _ = RequireSkillFile(manifest, _reference);
        }
        catch (McpSkillRejectedException exception)
        {
            await _reject(exception.Message, cancellationToken).ConfigureAwait(false);

            throw;
        }

        // Only a file the manifest declares is ever asked of the server.
        return Find(manifest, name) is { } file ? new Resource(name, file, this) : null;
    }

    /// <summary>No script of a remote skill is offered, whatever its name.</summary>
    public override ValueTask<AgentSkillScript?> GetScriptAsync(string name, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<AgentSkillScript?>(null);

    /// <summary>Reads and verifies the <c>SKILL.md</c> of a manifest.</summary>
    /// <exception cref="McpSkillRejectedException">A check refused it.</exception>
    public static async ValueTask<string> ReadSkillFileAsync(
        McpSkillServer server,
        McpSkillManifest manifest,
        McpSkillReference reference,
        CancellationToken cancellationToken)
    {
        var file = RequireSkillFile(manifest, reference);
        var contents = await server.ReadVerifiedAsync(file, cancellationToken).ConfigureAwait(false);

        if (contents is not TextResourceContents { Text: { } text })
        {
            throw new McpSkillRejectedException("SKILL.md is not a text file");
        }

        if (!McpSkillFrontmatter.TryRead(text, out var name, out _)
            || !string.Equals(name, reference.Name, StringComparison.Ordinal))
        {
            throw new McpSkillRejectedException("the name in the frontmatter of SKILL.md is not the skill's name");
        }

        return text;
    }

    /// <summary>The manifest's <c>SKILL.md</c> entry, after the checks that need no read.</summary>
    /// <exception cref="McpSkillRejectedException">
    /// The skill is dynamic, declares no <c>SKILL.md</c>, or does not have the pinned digest.
    /// </exception>
    public static McpSkillFile RequireSkillFile(McpSkillManifest manifest, McpSkillReference reference)
    {
        if (manifest.Files is null)
        {
            throw new McpSkillRejectedException("the skill is dynamic: it declares no digest to verify it against");
        }

        if (manifest.Files.Count > MaxFiles)
        {
            throw new McpSkillRejectedException(string.Create(
                CultureInfo.InvariantCulture,
                $"the skill's manifest declares more than {MaxFiles} files"));
        }

        if (!manifest.Uri.EndsWith("/" + SkillFileName, StringComparison.Ordinal) || manifest.SkillFile is not { } file)
        {
            throw new McpSkillRejectedException("the skill's manifest does not declare its SKILL.md");
        }

        if (reference.ContentSha256 is { } pin && !string.Equals(HexDigest(file.Digest), pin, StringComparison.OrdinalIgnoreCase))
        {
            throw new McpSkillRejectedException("the digest of SKILL.md is not the pinned one");
        }

        return file;
    }

    /// <summary>The hex part of a declared digest; <see langword="null"/> when it is not a SHA-256 one.</summary>
    public static string? HexDigest(string? digest)
        => digest is not null && digest.StartsWith("sha256:", StringComparison.Ordinal) ? digest["sha256:".Length..] : null;

    // Matched against the declared files only: by the path below the skill's directory, or by the full URI. A
    // path that would leave the directory is not matched, however it is escaped.
    private static McpSkillFile? Find(McpSkillManifest manifest, string name)
    {
        var root = manifest.Uri[..^SkillFileName.Length];
        var requested = name.StartsWith("./", StringComparison.Ordinal) ? name[2..] : name;

        foreach (var file in manifest.Files ?? [])
        {
            if (!file.Uri.StartsWith(root, StringComparison.Ordinal))
            {
                continue;
            }

            var segments = file.Uri[root.Length..].Split('/').Select(Uri.UnescapeDataString).ToArray();

            if (segments.Any(static segment => segment is "" or "." or ".." || segment.Contains('/', StringComparison.Ordinal) || segment.Contains('\\', StringComparison.Ordinal)))
            {
                continue;
            }

            if (string.Equals(string.Join('/', segments), requested, StringComparison.Ordinal)
                || string.Equals(file.Uri, name, StringComparison.Ordinal))
            {
                return file;
            }
        }

        return null;
    }

    // Kept for the life of this object, which is one run: a file that changes after it is rejected by its digest.
    private async ValueTask<McpSkillManifest> ManifestAsync(CancellationToken cancellationToken)
        => _manifest ??= await _server.GetAsync(_skillUri, cancellationToken).ConfigureAwait(false);

    private sealed class Resource(string name, McpSkillFile file, McpRemoteSkill skill) : AgentSkillResource(name, description: null)
    {
        public override async Task<object?> ReadAsync(IServiceProvider? serviceProvider = null, CancellationToken cancellationToken = default)
        {
            try
            {
                return await skill._server.ReadVerifiedAsync(file, cancellationToken).ConfigureAwait(false) switch
                {
                    TextResourceContents text => text.Text,
                    BlobResourceContents blob => string.Create(
                        CultureInfo.InvariantCulture,
                        $"[binary content, {blob.DecodedData.Length} bytes, {blob.MimeType ?? "unknown type"}]"),
                    _ => throw new McpSkillRejectedException("a file is neither text nor binary"),
                };
            }
            catch (McpSkillRejectedException exception)
            {
                await skill._reject(exception.Message, cancellationToken).ConfigureAwait(false);

                throw;
            }
        }
    }
}
