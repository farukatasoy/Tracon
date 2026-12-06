using Microsoft.Agents.AI;

namespace Tracon;

/// <summary>
/// Wraps every agent resolved from the catalog with Microsoft Agent Framework's
/// <see cref="ToolApprovalAgent"/> decorator and supplies persistent "do not ask again"
/// rules as automatic approval rules.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Order"/> is 20, which makes this the <em>innermost</em> of three decorators.
/// Approval must occur at the layer closest to the model call. If it occurred outside,
/// telemetry and run recording would include approval waiting time in their duration.
/// </para>
/// <para>
/// This class does <strong>not</strong> decide which tool needs approval.
/// <see cref="ToolRegistry"/> makes that decision. It wraps an approval-required tool
/// in <c>ApprovalRequiredAIFunction</c>, causing MAF to produce
/// <c>ToolApprovalRequestContent</c> instead of running the call. This class only
/// applies <em>automatic approval</em> rules: first the pre-check
/// (<see cref="ToolApprovalPreCheck"/>), which lets a call the tool chain would refuse through the approval step so that
/// no one is asked to approve it, then the rule that lets a recorded call of a continuation through
/// (<see cref="RecordedCallApproval"/>), then the persistent rules and policies.
/// </para>
/// </remarks>
internal sealed class ToolApprovalAgentDecorator : IAgentDecorator
{
    private readonly ToolApprovalRuleEvaluator _evaluator;

    /// <summary>Initializes a new approval decorator.</summary>
    /// <param name="evaluator">The evaluator that applies persistent rules.</param>
    /// <exception cref="ArgumentNullException"><paramref name="evaluator"/> is <see langword="null"/>.</exception>
    public ToolApprovalAgentDecorator(ToolApprovalRuleEvaluator evaluator)
    {
        ArgumentNullException.ThrowIfNull(evaluator);
        _evaluator = evaluator;
    }

    /// <inheritdoc />
    public int Order => 20;

    /// <inheritdoc />
    public AIAgent Decorate(AIAgent agent, AgentDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(descriptor);

        var agentName = descriptor.Name;

        var options = new ToolApprovalAgentOptions
        {
            // The pre-check goes first: a call a gate of the tool chain refuses is let through the approval step so that the
            // chain refuses it, and no request is opened for it. Every other call is the evaluator's, as before.
            AutoApprovalRules =
            [
                ToolApprovalPreCheck.RefusesAsync,

                // Second: a call of a continuation that the interrupted run recorded is answered from the record and runs
                // nothing, so no one is asked to approve it again. After the pre-check, so a refusal still comes first.
                RecordedCallApproval.PassesAsync,
                context => _evaluator.IsAutoApprovedAsync(agentName, context.FunctionCallContent),
            ],
        };

        return new ToolApprovalAgent(agent, options);
    }
}
