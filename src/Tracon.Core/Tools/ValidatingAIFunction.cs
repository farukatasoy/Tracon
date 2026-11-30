using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// Wraps an <see cref="AIFunction"/> with an <see cref="IToolArgumentsValidator"/>
/// check that runs before every call.
/// </summary>
/// <remarks>
/// <para>
/// Installed by <see cref="ToolWrapperChain.Compose"/> one layer
/// <strong>inside</strong> the authorization wrapper and <strong>outside</strong>
/// the timeout wrapper: a caller who cannot make the call at all is turned
/// away before its arguments are even inspected, and a malformed call never
/// consumes a timeout budget or waits on a human approval. For a tool that waits for approval
/// the framework's tool-call loop never invokes this layer for the call that asks, so the same check is also taken
/// <strong>before the request is opened</strong> (<see cref="ToolApprovalPreCheck"/> calls <see cref="ValidateAsync"/>
/// on this layer) and again here after the approval.
/// </para>
/// <para>
/// A rejection <strong>throws</strong> <see cref="TraconException"/> with
/// the validator's reason as its message. This is the opposite choice from
/// <see cref="AuthorizingAIFunction"/>, which returns a denial as an ordinary
/// successful result: an authorization denial is a legitimate business
/// outcome, but rejected arguments are a malformed call, and Microsoft Agent
/// Framework's own conversion of a thrown exception into a
/// <c>FunctionResultContent</c> is what makes the run record it as
/// <c>ToolFailed</c> instead of an ordinary result.
/// </para>
/// <para>
/// If <see cref="IToolArgumentsValidator.ValidateAsync"/> throws, the call is
/// rejected (fail-closed) with a generic reason. A gate that fails open on an
/// exception is not a gate.
/// </para>
/// <para>
/// A call the pre-check rejected is not validated a second time: the rejection the pre-check held for the call
/// (<see cref="ToolGateRefusals"/>) is the answer.
/// </para>
/// </remarks>
internal sealed class ValidatingAIFunction : DelegatingAIFunction
{
    /// <summary>The text of a rejection whose validator gave none.</summary>
    internal const string DefaultReason = "This tool call's arguments were rejected.";

    private readonly ToolDescriptor _descriptor;
    private readonly IToolArgumentsValidator _validator;
    private readonly ILogger<ValidatingAIFunction> _logger;

    /// <summary>Creates a new argument validation wrapper.</summary>
    /// <param name="innerFunction">The tool to wrap.</param>
    /// <param name="descriptor">The tool's descriptor, passed to the validator.</param>
    /// <param name="validator">The validation policy.</param>
    /// <param name="logger">The logger for a faulting validator.</param>
    public ValidatingAIFunction(
        AIFunction innerFunction,
        ToolDescriptor descriptor,
        IToolArgumentsValidator validator,
        ILogger<ValidatingAIFunction> logger)
        : base(innerFunction)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(validator);
        ArgumentNullException.ThrowIfNull(logger);

        _descriptor = descriptor;
        _validator = validator;
        _logger = logger;
    }

    /// <summary>Takes the decision of this layer for the arguments of a call.</summary>
    /// <param name="arguments">The call's bound arguments.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The decision. A failure of the validator is a rejection, not an exception; a cancellation is neither and is thrown.
    /// </returns>
    /// <remarks>
    /// The only place this decision is taken: <see cref="InvokeCoreAsync"/> asks it before the body runs and
    /// <see cref="ToolApprovalPreCheck"/> asks it before an approval request is opened.
    /// </remarks>
    internal async ValueTask<ToolArgumentsValidationResult> ValidateAsync(
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _validator.ValidateAsync(_descriptor, arguments, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
        {
            _logger.LogError(
                ex,
                "The tool arguments validator threw while checking '{ToolName}'; the call was rejected (fail-closed).",
                Name);

            return ToolArgumentsValidationResult.Invalid(
                "The argument validation check failed. This call was rejected and can be retried.");
        }
    }

    /// <inheritdoc />
    protected override async ValueTask<object?> InvokeCoreAsync(
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        var callId = FunctionInvokingChatClient.CurrentContext?.CallContent.CallId;

        // The rejection the pre-check made is the answer: validating again could accept what was rejected, and the body
        // would run with no one having approved it.
        if (callId is { Length: > 0 } && ToolGateRefusals.Take(callId, Name, ToolGate.Validation) is { } held)
        {
            throw new TraconException(held);
        }

        var result = await ValidateAsync(arguments, cancellationToken).ConfigureAwait(false);

        if (!result.IsValid)
        {
            throw new TraconException(result.Reason ?? DefaultReason);
        }

        return await base.InvokeCoreAsync(arguments, cancellationToken).ConfigureAwait(false);
    }
}
