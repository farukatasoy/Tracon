using Microsoft.Extensions.AI;
using ModelContextProtocol;
using ModelContextProtocol.Client;

namespace Tracon;

/// <summary>
/// Calls a remote MCP tool with a progress listener of its own, so the server's progress notifications of that call
/// become events of the run that made it.
/// </summary>
/// <remarks>
/// <para>
/// It sits directly around the discovered <see cref="McpClientTool"/> (or its task form, <see cref="McpTaskTool"/>),
/// inside <see cref="McpElicitingTool"/>. The tool object is shared by every run of the tenant, so the listener is made
/// per call and carries the run and the call itself: the SDK reports progress from the connection's receive loop, which
/// has none of the call's ambient state.
/// </para>
/// <para>
/// Outside a run there is nothing to record into, and no progress is asked for.
/// </para>
/// </remarks>
internal sealed class McpProgressTool : DelegatingAIFunction
{
    private readonly McpToolProgressSettings _settings;

    /// <summary>Wraps a discovered tool.</summary>
    /// <param name="remote">The tool as the MCP client discovered it, or its task form.</param>
    /// <param name="settings">The connection's progress settings.</param>
    public McpProgressTool(AIFunction remote, McpToolProgressSettings settings)
        : base(remote)
        => _settings = settings;

    /// <summary>Gets the tool it wraps.</summary>
    public AIFunction Remote => InnerFunction;

    /// <inheritdoc />
    protected override async ValueTask<object?> InvokeCoreAsync(
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        // Read here, in the call's own flow: the listener is called from the SDK's receive loop.
        if (TraconRunContext.Current?.Writer is not { } writer)
        {
            return await base.InvokeCoreAsync(arguments, cancellationToken).ConfigureAwait(false);
        }

        var callId = FunctionInvokingChatClient.CurrentContext?.CallContent.CallId;
        var pump = McpToolProgressPump.Start(writer, Name, callId, _settings, cancellationToken);

        // Disposed before the result goes back: the last value still waiting is written first, and nothing the server
        // sends after the call is written.
        await using (pump.ConfigureAwait(false))
        {
            AIFunction reporting = InnerFunction switch
            {
                McpClientTool client => client.WithProgress(pump),
                McpTaskTool task => task.WithProgress(pump),
                _ => InnerFunction,
            };

            return await reporting.InvokeAsync(arguments, cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>What a tool call's progress listener needs from its connection.</summary>
/// <param name="MaxEventsPerCall">The most events one call writes.</param>
/// <param name="MinInterval">The shortest time between two events.</param>
/// <param name="TimeProvider">The host's clock.</param>
/// <param name="Logger">The connection's logger.</param>
internal sealed record McpToolProgressSettings(
    int MaxEventsPerCall,
    TimeSpan MinInterval,
    TimeProvider TimeProvider,
    Microsoft.Extensions.Logging.ILogger Logger);
