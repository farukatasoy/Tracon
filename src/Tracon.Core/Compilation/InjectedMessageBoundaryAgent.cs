using System.Runtime.CompilerServices;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Wraps a compiled agent whose definition enables message injection. Strips echoed injected
/// user messages from outward <see cref="AgentResponse"/> and <see cref="AgentResponseUpdate"/>
/// streams while leaving the agent's own persisted chat history intact.
/// </summary>
internal sealed class InjectedMessageBoundaryAgent(AIAgent innerAgent) : DelegatingAIAgent(innerAgent)
{
    /// <inheritdoc />
    public override object? GetService(Type serviceType, object? serviceKey = null)
        => serviceType == typeof(MessageInjectionMarker) && serviceKey is null
            ? MessageInjectionMarker.Enabled
            : base.GetService(serviceType, serviceKey);

    /// <inheritdoc />
    protected override async Task<AgentResponse> RunCoreAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var response = await base.RunCoreAsync(messages, session, options, cancellationToken).ConfigureAwait(false);

        if (!response.Messages.Any(RunInjectionTracker.IsInjectedMessage))
        {
            return response;
        }

        var filtered = response.Messages.Where(static m => !RunInjectionTracker.IsInjectedMessage(m)).ToList();

        return new AgentResponse(filtered)
        {
            AgentId = response.AgentId,
            ResponseId = response.ResponseId,
            CreatedAt = response.CreatedAt,
            FinishReason = response.FinishReason,
            Usage = response.Usage,
            AdditionalProperties = response.AdditionalProperties,
            RawRepresentation = response.RawRepresentation,
        };
    }

    /// <inheritdoc />
    protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var update in base.RunCoreStreamingAsync(messages, session, options, cancellationToken)
            .ConfigureAwait(false))
        {
            if (update.MessageId?.StartsWith(RunInjectionTracker.MessageIdPrefix, StringComparison.Ordinal) == true)
            {
                continue;
            }

            yield return update;
        }
    }
}
