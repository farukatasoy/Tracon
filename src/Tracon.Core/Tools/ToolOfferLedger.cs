using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Holds the tools the model was last offered in this run, so a check that runs before an approval request can find
/// the tool a call names.
/// </summary>
/// <remarks>
/// <para>
/// The approval pre-check (<see cref="ToolApprovalPreCheck"/>) asks the layers of the tool's own chain, and it only
/// has the call's name. The tool registry cannot answer for every tool: the workspace tools and the searches Tracon
/// adds to a run are bound for the run and are not in it. The tools of the request are the one list that holds all of
/// them, and it is the list the tool-call loop itself looks the call up in.
/// </para>
/// <para>
/// Written by <see cref="ToolOfferChatClient"/> before the loop runs and read by the pre-check after the model has
/// answered. The same ambient-write/scoped-read pattern as <see cref="ToolAuthorizationAccumulator"/>: the ledger is
/// made with the scope, so a run's tools never reach another run.
/// </para>
/// </remarks>
internal sealed class ToolOfferLedger
{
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

    private sealed record Offer(IList<AITool>? Tools, CancellationToken Token);
}
