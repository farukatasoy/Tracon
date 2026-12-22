using Microsoft.Extensions.AI;

namespace Tracon.Core.UnitTests.Fakes;

/// <summary>
/// A fake <see cref="IMcpResourceMessageFactory"/>. Makes no real MCP
/// connection; it exists only to verify whether the compiler
/// (<see cref="AgentDefinitionCompiler"/>) calls the factory and adds what it reads.
/// </summary>
internal sealed class FakeMcpResourceMessageFactory : IMcpResourceMessageFactory
{
    /// <summary>The text of the message every read returns.</summary>
    public const string Material = "resource material";

    public IReadOnlyList<string>? LastResourceReferences { get; private set; }

    public string? LastTenantId { get; private set; }

    public Func<CancellationToken, ValueTask<ChatMessage?>> Create(IReadOnlyList<string> resourceReferences, string tenantId)
    {
        LastResourceReferences = resourceReferences;
        LastTenantId = tenantId;

        return static _ => new ValueTask<ChatMessage?>(new ChatMessage(ChatRole.User, Material));
    }
}
