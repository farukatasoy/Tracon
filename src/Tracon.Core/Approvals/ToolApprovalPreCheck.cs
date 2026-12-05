using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Asks the gates of the tool chain about a call to an approval-required tool BEFORE anyone is asked to approve it, so
/// that a call the chain is certain to refuse never opens an approval request.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The order the chain documents holds for a tool that waits for approval too.</strong> The tool chain runs
/// the tenant's tool policy, the authorization handler and the argument validator before the approval wait. But the
/// framework's tool-call loop does not invoke the function for a call that waits for approval: it replaces the call
/// with an approval request and returns, so none of those layers ran, and the person was asked to approve a call that
/// the chain would refuse a moment later. The approval record then said the opposite of what happened.
/// </para>
/// <para>
/// <strong>Where it sits, and why it does not reject.</strong> The framework's approval agent settles a request by rule
/// in one way only: it approves (a rule answers <see langword="true"/> to let a request through, or
/// <see langword="false"/> to leave it to the caller; no answer refuses it). A refusal sent as a rejected approval would
/// also reach the model as "must not be retried", which is the wrong advice for arguments the model should correct. So the
/// rule here lets a refused call through the approval step and the chain refuses it with its own words: the model reads the
/// text it reads for a tool without approval, and the run record, the event and the denial mark are the ones such a call
/// already has. The request is never shown, never recorded as pending and never reaches an AG-UI client.
/// </para>
/// <para>
/// <strong>The refusal is final.</strong> Letting a call through has one danger: if the chain decided a second time and
/// the answer changed, the body would run with no person having approved it. The refusal is therefore held in the session
/// (<see cref="ToolGateRefusals"/>) and the layer of the chain that made it reads it back and does not ask again. A call
/// that passes is asked again by the chain after the approval, because a permission can be taken away while a request
/// waits. A handler therefore sees an approved call twice, a call it refused once, and a call the validator rejected twice
/// (it allowed the call before the request, and the chain asks it again on the way to the validation layer).
/// </para>
/// <para>
/// <strong>What it asks.</strong> The layers of the tool named by the call, found through the tool's own chain
/// (<see cref="AIFunctionDeclaration"/> <c>GetService</c>): the authorization layer (policy, then handler) and then the
/// validation layer. It calls the very method each layer calls before its body (<see cref="AuthorizingAIFunction.AuthorizeAsync"/>,
/// <see cref="ValidatingAIFunction.ValidateAsync"/>), so there is no second copy of the decision. A tool with no such layer
/// (a tool the chain does not govern, a client tool) is left to ask as before. The tenant, the user and the run are read from
/// the same ambient scope the chain reads.
/// </para>
/// <para>
/// A handler or a validator that throws refuses the call (fail-closed), as it does in the chain. A cancellation is not a
/// refusal and is thrown; the token is the one of the model call that made the request.
/// </para>
/// </remarks>
internal static class ToolApprovalPreCheck
{
    /// <summary>
    /// The auto-approval rule that lets a refused call through the approval step.
    /// </summary>
    /// <param name="context">The framework's description of the request.</param>
    /// <returns>
    /// <see langword="true"/> when a gate of the tool chain refuses the call (the refusal is held for the chain to give);
    /// <see langword="false"/> when the call passes, the tool is not one the chain governs, or the run cannot hold a
    /// refusal, and the request goes on as it would have.
    /// </returns>
    public static async ValueTask<bool> RefusesAsync(ToolAutoApprovalRuleContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var call = context.FunctionCallContent;

        // A refusal has to be held for the chain to read it. Without a session or a call identity there is nowhere to hold
        // it, and a call let through with nothing held could run: the request is left as it was.
        if (call.CallId is not { Length: > 0 } callId ||
            context.Session is not { } session ||
            TraconRunContext.Current?.ToolCallGates is not { } gates ||
            gates.Find(call.Name) is not { } tool)
        {
            return false;
        }

        var cancellationToken = gates.CancellationToken;

        if (tool.GetService<AuthorizingAIFunction>() is { } authorizing)
        {
            var verdict = await authorizing.AuthorizeAsync(cancellationToken).ConfigureAwait(false);

            if (!verdict.IsAllowed)
            {
                ToolGateRefusals.Hold(session, callId, call.Name, ToolGate.Authorization, TextOrDefault(verdict.Reason, AuthorizingAIFunction.DefaultReason));

                return true;
            }
        }

        if (tool.GetService<ValidatingAIFunction>() is { } validating)
        {
            var verdict = await validating.ValidateAsync(new AIFunctionArguments(call.Arguments, StringComparer.Ordinal), cancellationToken).ConfigureAwait(false);

            if (!verdict.IsValid)
            {
                ToolGateRefusals.Hold(session, callId, call.Name, ToolGate.Validation, TextOrDefault(verdict.Reason, ValidatingAIFunction.DefaultReason));

                return true;
            }
        }

        // Every gate allows this call. A refusal the session still holds under its identity and tool was made for an earlier
        // call that reused the identity; it is not this call's answer, and it must not hide this call's request.
        ToolGateRefusals.Release(session, callId, call.Name);

        return false;
    }

    // A result can be built with no text. The framework's approval agent does not catch what a rule throws, so a refusal
    // with an empty or blank reason must not reach the holder as it is: it gets the default sentence the chain uses when a
    // reason is missing.
    private static string TextOrDefault(string? reason, string fallback)
        => string.IsNullOrWhiteSpace(reason) ? fallback : reason;
}
