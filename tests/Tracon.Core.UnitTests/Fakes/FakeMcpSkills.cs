using Microsoft.Agents.AI;

namespace Tracon.Core.UnitTests.Fakes;

/// <summary>Stands in for the <c>Tracon.Mcp</c> skill source: it yields the given remote skills.</summary>
internal sealed class FakeMcpSkills(params (string Server, string Name, string Description)[] skills) : IMcpSkillsSourceFactory
{
    public AgentSkillsSource Create(IReadOnlyList<McpSkillReference> references, Func<string> tenantId)
        => new Source(skills);

    private sealed class Source((string Server, string Name, string Description)[] skills) : AgentSkillsSource
    {
        public override Task<IList<AgentSkill>> GetSkillsAsync(AgentSkillsSourceContext context, CancellationToken cancellationToken = default)
            => Task.FromResult<IList<AgentSkill>>([.. skills.Select(static skill => new Remote(skill.Server, skill.Name, skill.Description))]);
    }

    private sealed class Remote(string server, string name, string description) : McpSkill
    {
        public override string Server => server;

        public override AgentSkillFrontmatter Frontmatter { get; } = new(name, description, compatibility: null);

        public override ValueTask<string> GetContentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult("Remote body.");
    }
}
