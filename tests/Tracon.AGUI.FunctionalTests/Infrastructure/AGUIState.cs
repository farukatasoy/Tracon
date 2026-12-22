using System.Text.Json;
using AGUI.Abstractions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Tracon.AGUI.FunctionalTests.Infrastructure;

/// <summary>Requests that carry a state or a context, and what the model and the history received of them.</summary>
internal static class AGUIState
{
    /// <summary>A user request with a state and, when given, one context item.</summary>
    public static RunAgentInput With(string thread, string run, string text, string? state, string? context = null)
    {
        var input = AGUIInputs.User(thread, text, run);

        if (state is not null)
        {
            using var document = JsonDocument.Parse(state);
            input.State = document.RootElement.Clone();
        }

        if (context is not null)
        {
            input.Context = [new AGUIContext { Description = "page", Value = context }];
        }

        return input;
    }

    /// <summary>The messages of a model request that carry the document named <paramref name="name"/>.</summary>
    public static IReadOnlyList<ChatMessage> Documents(IEnumerable<ChatMessage> messages, string name)
        => [.. messages.Where(message => message.Role == ChatRole.User
            && message.Text.StartsWith("-----BEGIN TRACON DOCUMENT-----\nName: " + name + "\n", StringComparison.Ordinal))];

    /// <summary>The stored conversation of a thread, as the agent reads it.</summary>
    public static async Task<IReadOnlyList<ChatMessage>> HistoryAsync(AGUITestHost host, string agentName, string thread)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var scope = host.Services.CreateScope();
        var agent = await scope.ServiceProvider.GetRequiredService<IAgentCatalog>().ResolveAsync(agentName, cancellationToken: cancellationToken);

        return await scope.ServiceProvider.GetRequiredService<AgentSessionManager>()
            .ReadHistoryAsync(agent!, thread, cancellationToken: cancellationToken) ?? [];
    }
}
