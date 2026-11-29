using Microsoft.Agents.AI;

namespace Tracon;

/// <summary>The gate of the tool chain that refused a call before its approval request.</summary>
internal enum ToolGate
{
    /// <summary>The tenant's tool policy or the <see cref="IToolAuthorizationHandler"/> refused it.</summary>
    Authorization = 0,

    /// <summary>The <see cref="IToolArgumentsValidator"/> rejected its arguments.</summary>
    Validation = 1,
}

/// <summary>A refusal held for one call.</summary>
internal sealed class HeldToolRefusal
{
    /// <summary>Gets the name of the <see cref="ToolGate"/> that refused the call.</summary>
    public required string Gate { get; init; }

    /// <summary>Gets the text the model reads as the call's result.</summary>
    public required string Reason { get; init; }
}

/// <summary>
/// The refusals the approval pre-check made, kept for the gates of the tool chain to read once.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Why a refusal has to be kept.</strong> A call to an approval-required tool that a gate refuses is not shown to
/// anyone: the approval agent is told to let it through, and the tool chain, which every approved call runs through,
/// refuses it with its own words (<see cref="ToolApprovalPreCheck"/>). If the chain decided a second time and the answer
/// changed (a handler that allows now what it refused a moment ago, a policy store that was unreadable and is readable
/// again, a different user answering a request of the same batch), the body would run with no person having approved it.
/// The gate therefore reads the refusal that was made and does not ask again.
/// </para>
/// <para>
/// <strong>Where it is kept.</strong> Twice. In the run's <see cref="ToolCallGateLedger"/>, which the gate reads without
/// depending on which session object the tool-call loop sees; and in the session's state bag, one key for each call, beside
/// the approval agent's own state. The second is for the run that comes after: the "let it through" answer of a call of a
/// batch that still has a request waiting is injected in the NEXT run, and the refusal has to be there with it. The two
/// are written in the same session and saved with it.
/// </para>
/// </remarks>
internal static class ToolGateRefusals
{
    private const string KeyPrefix = "Tracon.ToolGate.Refusal:";

    /// <summary>Keeps the refusal of one call.</summary>
    /// <param name="session">The session the approval agent runs in.</param>
    /// <param name="callId">The identity of the call, as the model made it.</param>
    /// <param name="gate">The gate that refused.</param>
    /// <param name="reason">The text the model reads as the call's result.</param>
    public static void Hold(AgentSession session, string callId, ToolGate gate, string reason)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrEmpty(callId);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        var held = new HeldToolRefusal { Gate = gate.ToString(), Reason = reason };

        TraconRunContext.Current?.ToolCallGates?.Hold(callId, held);
        session.StateBag.SetValue(KeyOf(callId), held, TraconCoreJsonContext.Default.Options);
    }

    /// <summary>Takes the refusal held for a call, when the given gate is the one that made it.</summary>
    /// <param name="callId">The identity of the call, as the model made it.</param>
    /// <param name="gate">The gate that asks.</param>
    /// <returns>
    /// The text the model reads as the call's result; <see langword="null"/> when no refusal is held for this gate, a
    /// call made outside a run included. A refusal of the other gate stays: that gate takes it.
    /// </returns>
    public static string? Take(string callId, ToolGate gate)
    {
        if (string.IsNullOrEmpty(callId))
        {
            return null;
        }

        var ledger = TraconRunContext.Current?.ToolCallGates;
        var session = AIAgent.CurrentRunContext?.Session;
        var key = KeyOf(callId);

        var held = ledger?.Peek(callId) ?? ReadFromSession(session, key);

        if (held is null || !string.Equals(held.Gate, gate.ToString(), StringComparison.Ordinal))
        {
            return null;
        }

        ledger?.Take(callId);
        session?.StateBag.TryRemoveValue(key);

        return held.Reason;
    }

    private static HeldToolRefusal? ReadFromSession(AgentSession? session, string key)
        => session is not null &&
           session.StateBag.TryGetValue<HeldToolRefusal>(key, out var held, TraconCoreJsonContext.Default.Options)
            ? held
            : null;

    private static string KeyOf(string callId) => KeyPrefix + callId;
}
