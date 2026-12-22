using System.Globalization;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Skills;
using ModelContextProtocol.Protocol;

namespace Tracon;

// MCPEXP005: ModelContextProtocol.Extensions.Skills marks its types experimental in 2.5.0. This file is the only
// one in this package that touches them; everything else works on the records of McpSkillModels, so an upgrade
// that changes the extension's API is fixed here.
#pragma warning disable MCPEXP005

/// <summary>The MCP Skills extension requests of one connected client, and the digest check of its files.</summary>
/// <param name="client">The connected client.</param>
internal sealed class McpSkillProtocol(McpClient client) : IMcpSkillTransport
{
    /// <inheritdoc />
    public bool SupportsSkills => client.ServerCapabilities.SupportsSkills();

    /// <inheritdoc />
    public async ValueTask<McpSkillPage> ListPageAsync(string? cursor, CancellationToken cancellationToken)
    {
        // Not the extension's ListSkillsAsync: it refuses the whole page for one entry it cannot read, and a server's other skills
        // went with it. The list is only a directory: before a skill is used it is read again with skills/get, which
        // the extension validates, and its file is checked against the digest declared there.
        var parameters = cursor is null ? new JsonObject() : new JsonObject { ["cursor"] = cursor };
        var response = await client
            .SendRequestAsync(new JsonRpcRequest { Method = "skills/list", Params = parameters }, cancellationToken)
            .ConfigureAwait(false);

        return ReadPage(response.Result);
    }

    /// <summary>Reads one page of <c>skills/list</c>, entry by entry.</summary>
    /// <param name="result">The JSON-RPC result.</param>
    /// <returns>The entries that could be read, and what was wrong with the others.</returns>
    /// <exception cref="InvalidDataException">The result has no list of skills.</exception>
    internal static McpSkillPage ReadPage(JsonNode? result)
    {
        if (result is not JsonObject page || page["skills"] is not JsonArray entries)
        {
            throw new InvalidDataException("The server answered 'skills/list' without a 'skills' array.");
        }

        var skills = new List<McpSkillManifest>(entries.Count);
        List<string>? unreadable = null;

        for (var index = 0; index < entries.Count; index++)
        {
            if (ReadEntry(entries[index], out var problem) is { } skill)
            {
                skills.Add(skill);
            }
            else
            {
                (unreadable ??= []).Add(string.Create(CultureInfo.InvariantCulture, $"entry {index} {problem}"));
            }
        }

        return new McpSkillPage(skills, TextOf(page["nextCursor"])) { Unreadable = unreadable ?? [] };
    }

    // What is said about a bad entry never quotes it: the text goes to the log and the entry is the server's.
    private static McpSkillManifest? ReadEntry(JsonNode? node, out string problem)
    {
        problem = string.Empty;

        if (node is not JsonObject entry)
        {
            problem = "is not an object";
        }
        else if (TextOf(entry["uri"]) is not { } uri || !uri.EndsWith("/SKILL.md", StringComparison.Ordinal))
        {
            problem = "has no 'uri' of a SKILL.md";
        }
        else if (entry["frontmatter"] is not JsonObject frontmatter)
        {
            problem = "has no 'frontmatter' object";
        }
        else if (!TryReadFiles(entry["resources"], out var files))
        {
            problem = "has 'resources' that are neither a list of files with a digest and a size nor \"dynamic\"";
        }
        else
        {
            return new McpSkillManifest(uri, TextOf(frontmatter["name"]), TextOf(frontmatter["description"]), files);
        }

        return null;
    }

    private static bool TryReadFiles(JsonNode? resources, out IReadOnlyList<McpSkillFile>? files)
    {
        files = null;

        if (resources is not JsonArray entries)
        {
            return string.Equals(TextOf(resources), "dynamic", StringComparison.Ordinal);
        }

        var read = new List<McpSkillFile>(entries.Count);

        foreach (var node in entries)
        {
            if (node is not JsonObject entry
                || TextOf(entry["uri"]) is not { } uri
                || TextOf(entry["digest"]) is not { } digest
                || McpRemoteSkill.HexDigest(digest) is null
                || entry["size"] is not JsonValue number
                || !number.TryGetValue<long>(out var size)
                || size < 0)
            {
                return false;
            }

            read.Add(new McpSkillFile(uri, digest, size));
        }

        files = read;

        return true;
    }

    private static string? TextOf(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <inheritdoc />
    public async ValueTask<McpSkillManifest> GetAsync(string uri, CancellationToken cancellationToken)
    {
        var result = await client
            .GetSkillAsync(new GetSkillRequestParams { Uri = uri }, cancellationToken)
            .ConfigureAwait(false);

        return ToManifest(result.Skill);
    }

    /// <inheritdoc />
    public async ValueTask<IList<ResourceContents>> ReadAsync(string uri, CancellationToken cancellationToken)
    {
        var result = await client
            .ReadResourceAsync(new ReadResourceRequestParams { Uri = uri }, cancellationToken)
            .ConfigureAwait(false);

        return result.Contents;
    }

    /// <summary>Checks one file that was read against its manifest entry: the URI, the size and the SHA-256 digest.</summary>
    /// <param name="file">The manifest entry.</param>
    /// <param name="contents">What the server returned.</param>
    /// <exception cref="InvalidDataException">The contents do not match the entry.</exception>
    public static void Verify(McpSkillFile file, ResourceContents contents)
        => SkillVerifier.Verify(new SkillResource { Uri = file.Uri, Digest = file.Digest, Size = file.Size }, contents);

    private static McpSkillManifest ToManifest(Skill skill)
        => new(
            skill.Uri,
            skill.Name,
            skill.Description,
            skill.Resources is { IsDynamic: false } resources
                ? [.. resources.Entries.Select(static entry => new McpSkillFile(entry.Uri, entry.Digest, entry.Size))]
                : null);
}
#pragma warning restore MCPEXP005
