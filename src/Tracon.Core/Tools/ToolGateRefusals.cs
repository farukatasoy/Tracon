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

    /// <summary>
    /// Gets the name of the tool the refused call named; <see langword="null"/> for a refusal a session kept before the name
    /// was kept, which applies to any call with its identity, as it always did.
    /// </summary>
    public string? ToolName { get; init; }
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
/// <para>
/// <strong>How long it lives.</strong> As long as its call. When the call enters the tool chain (<see cref="Claim"/>, at
/// the chain's outermost layer, before any gate decides), the session's copy is taken out and moved to the run's ledger, so
/// the refusal ends with the call whichever gate decides it: one that refuses first (the budget, a fresh authorization
/// refusal of a call whose held refusal is the validator's) used to leave the session's copy for ever, and a later call
/// that reused the identity was refused with words that were not its own. A refusal is bound to its call: the identity
/// and the tool's name. One that names another tool is stale and is dropped, never applied. A refusal whose call is never
/// made lives with that unanswered request; the readers of the pending requests read it to know the request was answered
/// by the refusal (<see cref="PendingToolApprovals"/>). It ends too when a later call of the same tool reuses the identity
/// and every gate allows it (<see cref="Release"/>): that call is not the refused one, and its request is asked about.
/// </para>
/// </remarks>
internal static class ToolGateRefusals
{
    private const string KeyPrefix = "Tracon.ToolGate.Refusal:";

    /// <summary>Keeps the refusal of one call.</summary>
    /// <param name="session">The session the approval agent runs in.</param>
    /// <param name="callId">The identity of the call, as the model made it.</param>
    /// <param name="toolName">The name of the tool the call names.</param>
    /// <param name="gate">The gate that refused.</param>
    /// <param name="reason">The text the model reads as the call's result.</param>
    public static void Hold(AgentSession session, string callId, string toolName, ToolGate gate, string reason)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrEmpty(callId);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        var held = new HeldToolRefusal { Gate = gate.ToString(), Reason = reason, ToolName = toolName };

        TraconRunContext.Current?.ToolCallGates?.Hold(callId, held);
        session.StateBag.SetValue(KeyOf(callId), held, TraconCoreJsonContext.Default.Options);
    }

    /// <summary>Takes the refusal held for a call, when the given gate is the one that made it.</summary>
    /// <param name="callId">The identity of the call, as the model made it.</param>
    /// <param name="toolName">The name of the tool the call names.</param>
    /// <param name="gate">The gate that asks.</param>
    /// <returns>
    /// The text the model reads as the call's result; <see langword="null"/> when no refusal is held for this gate, a
    /// call made outside a run included. A refusal of the other gate stays: that gate takes it.
    /// </returns>
    public static string? Take(string callId, string toolName, ToolGate gate)
    {
        if (string.IsNullOrEmpty(callId))
        {
            return null;
        }

        var ledger = TraconRunContext.Current?.ToolCallGates;
        var session = AIAgent.CurrentRunContext?.Session;
        var key = KeyOf(callId);

        var held = ledger?.Peek(callId) ?? ReadFromSession(session, key);

        if (held is null)
        {
            return null;
        }

        // A refusal of another tool under the same identity is stale: it is not this call's, so it is dropped and not applied.
        if (!Matches(held, toolName))
        {
            ledger?.Take(callId);
            session?.StateBag.TryRemoveValue(key);

            return null;
        }

        if (!string.Equals(held.Gate, gate.ToString(), StringComparison.Ordinal))
        {
            return null;
        }

        ledger?.Take(callId);
        session?.StateBag.TryRemoveValue(key);

        return held.Reason;
    }

    /// <summary>
    /// Moves the refusal the session holds for a call into the run's ledger as the call enters the tool chain, so it ends with
    /// the call whichever gate decides it.
    /// </summary>
    /// <param name="callId">The identity of the call, as the model made it.</param>
    /// <param name="toolName">The name of the tool the call names.</param>
    /// <remarks>
    /// Synchronous on purpose and called before any gate. A refusal of another tool under the same identity is dropped. With
    /// no run ledger (a call made outside a run) the session's copy stays where a gate reads it.
    /// </remarks>
    public static void Claim(string? callId, string toolName)
    {
        if (string.IsNullOrEmpty(callId))
        {
            return;
        }

        var ledger = TraconRunContext.Current?.ToolCallGates;
        var session = AIAgent.CurrentRunContext?.Session;
        var key = KeyOf(callId);

        if (ReadFromSession(session, key) is { } held)
        {
            if (!Matches(held, toolName))
            {
                session!.StateBag.TryRemoveValue(key);
            }
            else if (ledger is not null)
            {
                if (ledger.Peek(callId) is null)
                {
                    ledger.Hold(callId, held);
                }

                session!.StateBag.TryRemoveValue(key);
            }
        }

        if (ledger?.Peek(callId) is { } own && !Matches(own, toolName))
        {
            ledger.Take(callId);
        }
    }

    /// <summary>
    /// Ends the refusal the session holds for an earlier call with this identity and tool, when every gate allowed a call
    /// that reuses the identity.
    /// </summary>
    /// <param name="session">The session the approval agent runs in.</param>
    /// <param name="callId">The identity of the call every gate allowed.</param>
    /// <param name="toolName">The name of the tool the call names.</param>
    /// <remarks>
    /// <para>
    /// Some models give every call to a tool the same identity. A refusal held for an earlier call that never entered the
    /// chain would answer the request of the allowed call: it would not be listed as waiting and a decision on it would be
    /// refused, so the person could not approve a call that may run. The refusal is bound to its call, and the allowed call
    /// is another call.
    /// </para>
    /// <para>
    /// It cannot take the refusal from the refused call itself. The approval agent hands the refused call's "let it through"
    /// answer to the tool-call loop at the start of the next run, before the model makes another call, so by the time a later
    /// call is asked about the refused one has entered the chain (<see cref="Claim"/> moved its refusal to that run's ledger)
    /// or never will. A call of the same batch cannot share the identity: the approval agent refuses a batch whose requests
    /// repeat one before any rule is asked. Still, a refusal the run's ledger holds for the identity belongs to a call of this
    /// run, and the session's copy stays; the ledger is never touched here.
    /// </para>
    /// <para>
    /// Only the session's copy of a refusal for the same tool goes (a copy that names no tool is the same tool's, as it is for
    /// every reader). A refusal of another tool under the identity stays for <see cref="Claim"/> and <see cref="Take"/>, which
    /// drop it as stale. Called by the pre-check only, after every gate allowed the call.
    /// </para>
    /// </remarks>
    public static void Release(AgentSession session, string callId, string toolName)
    {
        ArgumentNullException.ThrowIfNull(session);

        if (string.IsNullOrEmpty(callId) || TraconRunContext.Current?.ToolCallGates?.Peek(callId) is not null)
        {
            return;
        }

        var key = KeyOf(callId);

        if (ReadFromSession(session, key) is { } held && Matches(held, toolName))
        {
            session.StateBag.TryRemoveValue(key);
        }
    }

    /// <summary>Whether the session holds a refusal for the call <paramref name="callId"/> of <paramref name="toolName"/>.</summary>
    /// <param name="session">The session.</param>
    /// <param name="callId">The identity of the call.</param>
    /// <param name="toolName">The name of the tool the call names.</param>
    /// <returns><see langword="true"/> when a refusal of this call is kept: its request was answered by the refusal.</returns>
    public static bool IsHeld(AgentSession? session, string? callId, string toolName)
        => !string.IsNullOrEmpty(callId) && ReadFromSession(session, KeyOf(callId)) is { } held && Matches(held, toolName);

    private static bool Matches(HeldToolRefusal held, string toolName)
        => held.ToolName is null || string.Equals(held.ToolName, toolName, StringComparison.Ordinal);

    private static HeldToolRefusal? ReadFromSession(AgentSession? session, string key)
        => session is not null &&
           session.StateBag.TryGetValue<HeldToolRefusal>(key, out var held, TraconCoreJsonContext.Default.Options)
            ? held
            : null;

    private static string KeyOf(string callId) => KeyPrefix + callId;
}
