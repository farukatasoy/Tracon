using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Lets a call of a continued run through the approval step when the interrupted run recorded the same call, so that no one
/// is asked a second time to approve a call that is answered from the record and runs nothing.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Why.</strong> A continuation sends the interrupted turn again, and the model makes again the calls it made before
/// the crash. A call the interrupted run recorded is answered from the record by the player that wraps the tool
/// (<see cref="RecordedToolPlayback"/>); its body does not run. If such a call waits for approval, the person is asked to
/// approve a call that has no effect, the approval record says "approved" for it, and the run that carries out the decision
/// is compiled without the player and runs the body a second time. The record proves the call passed its approval and ran
/// in the interrupted run; the player proves it does not run again.
/// </para>
/// <para>
/// <strong>What counts as a record.</strong> Only the ledger the continuation built from the interrupted run, found through
/// the tool the model was offered (<see cref="ToolCallGateLedger.Find"/>), and only an entry that came from the store, under
/// the same tool name and the same arguments, formatted the way the player formats them
/// (<see cref="RecordedToolPlayback.HasRecord"/>). A call whose name or any argument differs asks for approval. A run with
/// no ledger (every run that is not a continuation or a replay) has no record, and the rule never lets a call through.
/// </para>
/// <para>
/// <strong>The rule only looks.</strong> The one place that consumes a record is the player. Two identical calls of one
/// turn see the same record, and both are let through; one takes the record. So every call the rule lets through is marked,
/// in the run's ledger and in the session (<see cref="ToolCallGateLedger.MarkRecordPass"/>), and the tool chain refuses a
/// marked call that reaches it (<see cref="ThrowIfPassedWithoutRecord"/>): a marked call never runs its body. The session
/// copy is for the run that comes after: the approval agent holds a call it approved by rule until every request of its
/// batch is answered, and the run that carries out the decision has no player. A call that cannot be marked (no identity,
/// no session, no run ledger, a tool without the chain) is not let through.
/// </para>
/// <para>
/// <strong>No trace of its own.</strong> A call let through here opens no request and writes no decision, the same as a
/// call a persistent rule approves. Its one approval is the interrupted run's.
/// </para>
/// </remarks>
internal static class RecordedCallApproval
{
    private const string KeyPrefix = "Tracon.ToolPlayback.RecordPass:";

    /// <summary>The auto-approval rule that lets a recorded call through the approval step.</summary>
    /// <param name="context">The framework's description of the request.</param>
    /// <returns>
    /// <see langword="true"/> when the call's tool is played back from a record of the interrupted run and that record holds
    /// this call; <see langword="false"/> otherwise, and the request goes on as it would have.
    /// </returns>
    public static ValueTask<bool> PassesAsync(ToolAutoApprovalRuleContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var call = context.FunctionCallContent;

        if (call.CallId is not { Length: > 0 } callId ||
            context.Session is not { } session ||
            TraconRunContext.Current?.ToolCallGates is not { } gates)
        {
            return new ValueTask<bool>(false);
        }

        // A mark the session still holds under this identity and tool was made for an earlier call that reused the
        // identity. It is not this call's, and it must not refuse this call if it is approved by a person.
        if (!gates.IsRecordPass(callId, call.Name))
        {
            RemoveFromSession(session, callId, call.Name);
        }

        if (gates.Find(call.Name) is not { } tool ||
            tool.GetService<RecordedToolPlayback>() is not { } playback ||
            tool.GetService<ExplainedFailureAIFunction>() is null ||
            !playback.HasRecord(call.Name, new AIFunctionArguments(call.Arguments, StringComparer.Ordinal)))
        {
            return new ValueTask<bool>(false);
        }

        gates.MarkRecordPass(callId, call.Name);
        session.StateBag.SetValue(KeyOf(callId), call.Name, TraconCoreJsonContext.Default.Options);

        return new ValueTask<bool>(true);
    }

    /// <summary>Ends the mark of a call the player answered from the record.</summary>
    /// <param name="callId">The identity of the call; nothing happens when it is empty.</param>
    /// <param name="toolName">The name of the tool the call names.</param>
    public static void Forget(string? callId, string toolName)
    {
        if (string.IsNullOrEmpty(callId))
        {
            return;
        }

        TraconRunContext.Current?.ToolCallGates?.ForgetRecordPass(callId, toolName);

        if (AIAgent.CurrentRunContext?.Session is { } session)
        {
            RemoveFromSession(session, callId, toolName);
        }
    }

    /// <summary>Refuses a call that was let through approval because of a record and found no record to be answered from.</summary>
    /// <param name="toolName">The name of the tool being called.</param>
    /// <exception cref="TraconException">The call was let through because of a record; its body must not run.</exception>
    /// <remarks>
    /// Called by the tool chain before any of its layers runs the body. The call identity, the run's ledger and the session
    /// are read in the synchronous part of the call. The mark is spent: a later call that reuses the identity is asked about
    /// on its own.
    /// </remarks>
    public static void ThrowIfPassedWithoutRecord(string toolName)
    {
        if (FunctionInvokingChatClient.CurrentContext?.CallContent.CallId is not { Length: > 0 } callId)
        {
            return;
        }

        var gates = TraconRunContext.Current?.ToolCallGates;
        var session = AIAgent.CurrentRunContext?.Session;

        var markedInThisRun = gates?.IsRecordPass(callId, toolName) == true;

        if (!markedInThisRun && !IsHeld(session, callId, toolName))
        {
            return;
        }

        Forget(callId, toolName);

        // Marked in this run: a twin call took the one record, and this call has none. Held from the run before: the call
        // had its record there and was held only until the other requests of its batch were answered; it already ran in
        // the interrupted run, and calling it again would repeat its effect.
        throw new TraconException(markedInThisRun
            ? $"The call to '{toolName}' was let through approval because the interrupted run had already made it, but no " +
              "recorded result is left for it, so it did not run. Call the tool again if it is still needed; a new call " +
              "asks for approval."
            : $"The call to '{toolName}' already ran in the interrupted run, before it was continued, so it did not run " +
              "again here. Do not call it again with the same arguments unless its effect must be repeated; a new call " +
              "asks for approval.");
    }

    private static bool IsHeld(AgentSession? session, string callId, string toolName)
        => session is not null
        && session.StateBag.TryGetValue<string>(KeyOf(callId), out var marked, TraconCoreJsonContext.Default.Options)
        && string.Equals(marked, toolName, StringComparison.Ordinal);

    private static void RemoveFromSession(AgentSession session, string callId, string toolName)
    {
        if (IsHeld(session, callId, toolName))
        {
            session.StateBag.TryRemoveValue(KeyOf(callId));
        }
    }

    private static string KeyOf(string callId) => KeyPrefix + callId;
}
