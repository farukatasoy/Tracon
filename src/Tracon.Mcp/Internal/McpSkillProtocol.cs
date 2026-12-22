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
        var page = await client
            .ListSkillsAsync(new ListSkillsRequestParams { Cursor = cursor }, cancellationToken)
            .ConfigureAwait(false);

        return new McpSkillPage([.. page.Skills.Select(ToManifest)], page.NextCursor);
    }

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
