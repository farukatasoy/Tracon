using System.Collections.Concurrent;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// What a run knows about its tool calls before the tool chain runs them: the tools the model was offered, so a check
/// that runs before an approval request can find the tool a call names, and the refusals that check made.
/// </summary>
/// <remarks>
/// <para>
/// <strong>The offer.</strong> The approval pre-check (<see cref="ToolApprovalPreCheck"/>) asks the layers of the tool's
/// own chain, and it only has the call's name. The tool registry cannot answer for every tool: the workspace tools and the
/// searches Tracon adds to a run are bound for the run and are not in it. The tools of the request are the one list that
/// holds all of them, and it is the list the tool-call loop itself looks the call up in. Written by
/// <see cref="ToolOfferChatClient"/> before the loop runs, read by the pre-check after the model has answered.
/// </para>
/// <para>
/// <strong>The refusals.</strong> The in-run half of <see cref="ToolGateRefusals"/>: a refusal the pre-check made is read by
/// the gate of the chain that made it, once. The session holds the same refusal for the run that comes after (a call of a
/// batch that still has a request waiting runs in the next run); this ledger holds it for the run that made it, without
/// depending on which session object the tool-call loop sees.
/// </para>
/// <para>
/// The same ambient-write/scoped-read pattern as <see cref="ToolAuthorizationAccumulator"/>: the ledger is made with the
/// scope, so one run's tools and refusals never reach another run.
/// </para>
/// </remarks>
internal sealed class ToolCallGateLedger
{
    private readonly ConcurrentDictionary<string, HeldToolRefusal> _refusals = new(StringComparer.Ordinal);

    private volatile Offer? _offer;

    /// <summary>Gets the token of the call that offered the tools; the pre-check is bound by the same cancellation.</summary>
    public CancellationToken CancellationToken => _offer?.Token ?? CancellationToken.None;

    /// <summary>Records the tools of a model call.</summary>
    /// <param name="tools">The tools of the request, or <see langword="null"/> when it offers none.</param>
    /// <param name="cancellationToken">The cancellation token of the call.</param>
    public void Record(IList<AITool>? tools, CancellationToken cancellationToken)
        => _offer = new Offer(tools, cancellationToken);

    /// <summary>Finds the tool a call names, the way the tool-call loop does.</summary>
    /// <param name="name">The tool name of the call.</param>
    /// <returns>The first declared function with that name; <see langword="null"/> when the model was offered none.</returns>
    public AIFunctionDeclaration? Find(string name)
    {
        if (_offer?.Tools is not { } tools)
        {
            return null;
        }

        foreach (var tool in tools)
        {
            if (tool is AIFunctionDeclaration declaration && string.Equals(tool.Name, name, StringComparison.Ordinal))
            {
                return declaration;
            }
        }

        return null;
    }

    /// <summary>Holds the refusal of one call for the run.</summary>
    /// <param name="callId">The identity of the call, as the model made it.</param>
    /// <param name="refusal">The refusal.</param>
    public void Hold(string callId, HeldToolRefusal refusal) => _refusals[callId] = refusal;

    /// <summary>Reads the refusal held for a call without taking it.</summary>
    /// <param name="callId">The identity of the call.</param>
    /// <returns>The refusal; <see langword="null"/> when the run holds none for the call.</returns>
    public HeldToolRefusal? Peek(string callId) => _refusals.TryGetValue(callId, out var held) ? held : null;

    /// <summary>Takes the refusal held for a call, once.</summary>
    /// <param name="callId">The identity of the call.</param>
    /// <returns>The refusal; <see langword="null"/> when the run holds none for the call.</returns>
    public HeldToolRefusal? Take(string callId) => _refusals.TryRemove(callId, out var held) ? held : null;

    private sealed record Offer(IList<AITool>? Tools, CancellationToken Token);
}
