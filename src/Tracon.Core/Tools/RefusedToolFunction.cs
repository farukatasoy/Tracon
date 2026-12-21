using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Stands in the place of a tool that needs approval in a run that cannot ask for it: the model sees the tool, and a call
/// gets an explained refusal instead of the body.
/// </summary>
/// <remarks>
/// It answers no <c>GetService</c> question of the wrapped tool, so the tool-call loop
/// finds no approval marker and opens no request.
/// </remarks>
/// <param name="innerFunction">The tool that does not run.</param>
internal sealed class RefusedToolFunction(AIFunction innerFunction) : DelegatingAIFunction(innerFunction)
{
    /// <inheritdoc />
    public override object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);

        return serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;
    }

    /// <inheritdoc />
    protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        if (FunctionInvokingChatClient.CurrentContext?.CallContent.CallId is { Length: > 0 } callId)
        {
            TraconRunContext.Current?.ToolAuthorization?.RecordDenied(callId);
        }

        return new ValueTask<object?>(
            $"The tool '{Name}' was not run: it needs approval, and this run cannot ask for approval for it, because it " +
            "did not go through the configured agent. Run the configured agent, not an agent taken out of it.");
    }
}
