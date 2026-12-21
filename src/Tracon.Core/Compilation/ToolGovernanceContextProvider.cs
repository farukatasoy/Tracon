using Microsoft.Agents.AI;

namespace Tracon;

/// <summary>
/// The last context provider of an agent that names extensions: it applies the agent's tool rules
/// (<see cref="ExtensionToolGovernance"/>) to the tools of a run that skipped <see cref="ToolGovernanceAgent"/>.
/// </summary>
/// <remarks>
/// <para>
/// A wrapper an extension adds can take the chat agent or the harness agent out of the configured agent with
/// <c>GetService</c> and run it itself. That run never meets the agent around it, and the framework's loop and approval
/// handling would see the bare tools. A context provider is part of the inner agent, so it sees every such run.
/// </para>
/// <para>
/// A run of the configured agent is left alone here: its rules are applied above the framework's middleware, after a
/// function middleware has wrapped the tools, so that a refused call never reaches the middleware of an extension's
/// tool.
/// </para>
/// </remarks>
/// <param name="governance">The tool rules of the agent.</param>
internal sealed class ToolGovernanceContextProvider(ExtensionToolGovernance governance) : AIContextProvider
{
    /// <inheritdoc />
    protected override ValueTask<AIContext> InvokingCoreAsync(InvokingContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var input = context.AIContext;

        if (input.Tools is null || ToolRulesRun.Of(AIAgent.CurrentRunContext?.RunOptions?.AdditionalProperties, governance) is not null)
        {
            return new ValueTask<AIContext>(input);
        }

        return new ValueTask<AIContext>(new AIContext
        {
            Instructions = input.Instructions,
            Messages = input.Messages,
            Tools = governance.GovernProvided(input.Tools),
        });
    }
}
