using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// The single place the tool wrapper chain is composed. The code-defined
/// tool registry (<see cref="ToolRegistry"/>) and the MCP tenant tool set
/// (<c>McpTenantTools</c>) both call this method, so a new layer added here
/// reaches every tool source at once — before this type existed, the chain
/// was built by hand in both places and a layer added to one could silently
/// miss the other.
/// </summary>
/// <remarks>
/// Composition order (outermost first): CallRecording -&gt; ExplainedFailure -&gt; BudgetGating -&gt;
/// Authorizing -&gt; Validating -&gt; Timeout -&gt; ApprovalRequired -&gt; Truncating -&gt; the real function.
/// ApprovalRequired is also present for a tool without the approval flag whose name has a code-defined policy, in a
/// <see cref="PolicyGatedApprovalAIFunction"/> marker.
/// CallRecording gates and changes nothing: it writes the call into the run's ledger when it starts and
/// when it ends, and hands the result or the exception on as it received it. It sits outside ExplainedFailure
/// so that it sees every call that reaches the chain, a refused one included, and the result the model reads.
/// The ledger is how a run that does not stream keeps the rows of its calls when it fails.
/// Budget gating runs first among the layers that decide: a tree whose budget is spent
/// starts no tool, so there is no handler to ask, no argument to validate and no
/// approval to wait for. Its refusal is an exception that ExplainedFailure, just
/// outside it, turns into the tool's result.
/// Authorization runs before everything else that follows: asking for approval, waiting
/// out a timeout, or validating arguments for a call the caller could never
/// make is backwards. The layer asks two gates, the tenant's tool policy first and then the
/// consumer's <see cref="IToolAuthorizationHandler"/>; a call needs both. Validation runs before the timeout and the approval
/// wait: a malformed call should not consume a timeout budget or wait on a
/// human decision. Timeout sits outside approval: <c>ApprovalRequiredAIFunction</c>
/// never blocks on the human decision within one call — the decision resumes
/// as a NEW run — so this ordering only ever bounds the tool's own
/// execution. Truncating sits directly around the real function, inside
/// approval: it must see only the tool's own output, never the
/// pending-approval signal <c>ApprovalRequiredAIFunction</c> produces instead
/// of running the body.
/// <para>
/// <strong>The order above is the order of a call that runs. A call that waits for approval does not run the
/// chain.</strong> The framework's tool-call loop finds <c>ApprovalRequiredAIFunction</c> through the chain
/// (<c>GetService</c>) and answers the call with an approval request without invoking the function, so no layer
/// outside the approval layer runs for it. The two gates that decide whether the call may be made at all,
/// Authorizing and Validating, are therefore also asked <em>before the request is opened</em>, by
/// <see cref="ToolApprovalPreCheck"/>, which calls the very methods the layers call before the body
/// (<see cref="AuthorizingAIFunction.AuthorizeAsync"/>, <see cref="ValidatingAIFunction.ValidateAsync"/>): a call
/// that either gate refuses opens no request. A call that passes is asked again by the chain after the approval, before the body,
/// because a permission can be taken away while a request waits; a call that was refused before the request is not decided
/// a second time (<see cref="ToolGateRefusals"/>). The other layers are not part of the pre-check: the budget gate refuses a
/// call after its approval as before, and the timeout bounds the body only.
/// </para>
/// </remarks>
internal static class ToolWrapperChain
{
    /// <summary>Builds the final, wrapped declaration for one tool registration.</summary>
    /// <param name="registration">The registration to wrap.</param>
    /// <param name="descriptor">
    /// The registration's already-built descriptor. Its <see cref="ToolDescriptor.Effect"/>
    /// is passed to the authorization handler as-is — a caller that promotes an
    /// MCP tool's effect (Read -&gt; External) does so before building this
    /// descriptor, not inside this method.
    /// </param>
    /// <param name="authorizationHandler">The authorization policy applied before every server-side call.</param>
    /// <param name="policyGate">
    /// The tenant tool policy, checked in the same layer and before <paramref name="authorizationHandler"/>.
    /// Every caller passes the container's gate: a tool source that built its chain without one would run every
    /// tool for every tenant.
    /// </param>
    /// <param name="approvalPolicies">
    /// The code-defined approval policies. A tool registered without <c>RequiresApproval</c> whose name has a policy is
    /// wrapped for approval all the same, so the policy decides every call of it. Every caller passes the container's
    /// registry: a tool source that left it out would run a tool its host holds behind a policy without asking.
    /// </param>
    /// <param name="validator">The argument validation policy applied before every server-side call.</param>
    /// <param name="defaultTimeout">The timeout applied when the registration sets none.</param>
    /// <param name="defaultMaxOutputBytes">The output byte limit applied when the registration sets none.</param>
    /// <param name="attribution">The run attribution context, or <see langword="null"/> when none is registered.</param>
    /// <param name="authorizingLogger">The logger passed to the installed <see cref="AuthorizingAIFunction"/>.</param>
    /// <param name="timeoutLogger">The logger passed to the installed <see cref="TimeoutAIFunction"/>.</param>
    /// <param name="validatingLogger">The logger passed to the installed <see cref="ValidatingAIFunction"/>, when one is installed.</param>
    /// <param name="timeProvider">The time source of the tool timeout; the system's when omitted.</param>
    /// <returns>
    /// The wrapped, invocable declaration for a server-side tool, or
    /// <paramref name="registration"/>'s own declaration unchanged for a
    /// client-side (declaration-only) tool.
    /// </returns>
    /// <exception cref="TraconException">
    /// <paramref name="registration"/> requires approval but its body is not
    /// an <see cref="AIFunction"/> — a client-side tool has no server-side
    /// body to defer.
    /// </exception>
    internal static AIFunctionDeclaration Compose(
        TraconToolRegistration registration,
        ToolDescriptor descriptor,
        IToolAuthorizationHandler authorizationHandler,
        TenantToolPolicyGate policyGate,
        ToolApprovalPolicyRegistry approvalPolicies,
        IToolArgumentsValidator validator,
        TimeSpan defaultTimeout,
        int? defaultMaxOutputBytes,
        IRunAttributionContext? attribution,
        ILogger<AuthorizingAIFunction> authorizingLogger,
        ILogger<TimeoutAIFunction> timeoutLogger,
        ILogger<ValidatingAIFunction> validatingLogger,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(authorizationHandler);
        ArgumentNullException.ThrowIfNull(policyGate);
        ArgumentNullException.ThrowIfNull(approvalPolicies);
        ArgumentNullException.ThrowIfNull(validator);
        ArgumentNullException.ThrowIfNull(authorizingLogger);
        ArgumentNullException.ThrowIfNull(timeoutLogger);
        ArgumentNullException.ThrowIfNull(validatingLogger);

        if (registration.Function is not AIFunction invocable)
        {
            if (registration.RequiresApproval)
            {
                throw new TraconException(
                    $"Tool '{registration.Function.Name}' cannot require approval: it runs on the client and has no " +
                    "server-side body to defer. Approval and client-side tools are separate mechanisms.");
            }

            // Declaration-only (client-side) tool: the server never invokes
            // it, so there is no execution to authorize, validate, or bound
            // with a timeout.
            return registration.Function;
        }

        var effectiveMaxOutputBytes = registration.MaxOutputBytes ?? defaultMaxOutputBytes;

        // This wrapper also canonicalizes every inline result and fails
        // closed for a raw CLR object without generated type information. It
        // is therefore present even when no explicit output budget is
        // configured; int.MaxValue means no practical trimming limit while
        // retaining the canonicalization boundary.
        AIFunction wrapped = new TruncatingAIFunction(invocable, effectiveMaxOutputBytes ?? int.MaxValue);

        // A policy judges every call of its tool, but only a call that is already waiting for approval reaches the
        // framework's approval rules. A tool without the flag never waits, so a policy that said Required for it changed
        // nothing and the body ran. The tool is wrapped for approval because its name has a policy, and marked, so the
        // evaluator can tell that its policy is the only reason it asks. A tool the host or the framework already wrapped
        // asks without this.
        wrapped = registration.RequiresApproval
            ? new ApprovalRequiredAIFunction(wrapped)
            : invocable.GetService<ApprovalRequiredAIFunction>() is null && approvalPolicies.Contains(invocable.Name)
                ? new PolicyGatedApprovalAIFunction(new ApprovalRequiredAIFunction(wrapped))
                : wrapped;

        wrapped = new TimeoutAIFunction(
            wrapped,
            registration.Timeout ?? defaultTimeout,
            timeoutLogger,
            timeProvider ?? TimeProvider.System);

        // A no-op validator (the untouched default) adds no layer: an
        // installation that never registers its own validator pays no extra
        // cost on the call path — the same pattern ContentGuardPipeline.HasGuards uses.
        wrapped = validator is NoOpToolArgumentsValidator
            ? wrapped
            : new ValidatingAIFunction(wrapped, descriptor, validator, validatingLogger);

        wrapped = new AuthorizingAIFunction(
            wrapped,
            authorizationHandler,
            policyGate,
            descriptor.Effect,
            registration.RequiredPermission,
            attribution,
            authorizingLogger);

        // Before the authorization handler: the budget read is in memory and the
        // handler is the consumer's code, perhaps a network call. A spent run does not
        // ask it. Inside ExplainedFailure, which carries the refusal to the model.
        wrapped = new BudgetGatingAIFunction(wrapped);

        // Covers every layer beneath it: a rejected argument, a denied call, a
        // timeout and the tool's own body all reach the model with the sentence
        // Tracon wrote instead of "Error: Function failed."
        wrapped = new ExplainedFailureAIFunction(wrapped);

        // Outermost, so the ledger holds every call that reaches the chain and the
        // result the model reads. It changes neither (see CallRecordingAIFunction).
        return new CallRecordingAIFunction(wrapped);
    }
}
