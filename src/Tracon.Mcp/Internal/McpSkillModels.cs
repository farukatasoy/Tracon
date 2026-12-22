using ModelContextProtocol.Protocol;

namespace Tracon;

/// <summary>One file a skill's manifest declares.</summary>
/// <param name="Uri">The resource URI of the file.</param>
/// <param name="Digest">The declared digest, <c>sha256:</c> and 64 hex characters.</param>
/// <param name="Size">The declared size in bytes.</param>
internal sealed record McpSkillFile(string Uri, string Digest, long Size);

/// <summary>A skill as a server's <c>skills/list</c> or <c>skills/get</c> describes it.</summary>
/// <param name="Uri">The URI of the skill's <c>SKILL.md</c>.</param>
/// <param name="Name">The name in the frontmatter the server declares.</param>
/// <param name="Description">The description in the frontmatter the server declares.</param>
/// <param name="Files">The declared files; <see langword="null"/> for a dynamic skill, which declares no digest.</param>
internal sealed record McpSkillManifest(string Uri, string? Name, string? Description, IReadOnlyList<McpSkillFile>? Files)
{
    /// <summary>The <c>SKILL.md</c> entry of the manifest; <see langword="null"/> when it declares none.</summary>
    public McpSkillFile? SkillFile => Files?.FirstOrDefault(file => string.Equals(file.Uri, Uri, StringComparison.Ordinal));
}

/// <summary>One page of a server's skill list.</summary>
/// <param name="Skills">The skills of the page.</param>
/// <param name="NextCursor">The cursor of the next page; <see langword="null"/> at the end.</param>
internal sealed record McpSkillPage(IReadOnlyList<McpSkillManifest> Skills, string? NextCursor)
{
    /// <summary>Gets what was wrong with each entry of the page that could not be read; those entries are not in <see cref="Skills"/>.</summary>
    public IReadOnlyList<string> Unreadable { get; init; } = [];
}

/// <summary>
/// The requests of the MCP Skills extension against one server, with nothing cached, limited or checked.
/// </summary>
/// <remarks>
/// <see cref="McpSkillProtocol"/> is the implementation; <see cref="McpSkillServer"/> puts the limits, the
/// time limit and the verification on top of it.
/// </remarks>
internal interface IMcpSkillTransport
{
    /// <summary>Gets whether the server declared the Skills extension.</summary>
    bool SupportsSkills { get; }

    /// <summary>Reads one page of <c>skills/list</c>.</summary>
    ValueTask<McpSkillPage> ListPageAsync(string? cursor, CancellationToken cancellationToken);

    /// <summary>Reads <c>skills/get</c> of one skill.</summary>
    ValueTask<McpSkillManifest> GetAsync(string uri, CancellationToken cancellationToken);

    /// <summary>Reads <c>resources/read</c> of one file.</summary>
    ValueTask<IList<ResourceContents>> ReadAsync(string uri, CancellationToken cancellationToken);
}
