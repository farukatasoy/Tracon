using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Writes a tool call into the run's <see cref="ToolCallLedger"/> when it starts and when it ends, so the run
/// record has the call whatever way the run ends.
/// </summary>
/// <remarks>
/// <para>
/// The run recorder reads a tool call from the messages of the model's answer. A run that does not stream has them
/// only when it succeeds; a run that fails at its next model call, or is cancelled, has none. This layer records the
/// call where it happens, and the recorder reads the ledger when the run closes (<see cref="ToolCallLedger"/>).
/// </para>
/// <para>
/// Installed by <see cref="ToolWrapperChain.Compose"/> OUTSIDE <see cref="ExplainedFailureAIFunction"/>, the
/// outermost layer of the chain, for two reasons. A call the budget gate or the authorization handler refuses
/// is a call too, and only the outermost point sees every call that reaches the chain. And the result it keeps is
/// the one the tool-call loop and the model read: the sentence an explained failure or a denial turned into the
/// result, not the exception under it.
/// </para>
/// <para>
/// <strong>It records and changes nothing.</strong> The result, the exception and their order reach the loop exactly
/// as they would without this layer. Its one <c>catch</c> notes an exception in the ledger and throws it again as it
/// is, so the exception travels on unchanged. A call that is cancelled stays open in the
/// ledger on purpose: the run ended before the result, and the run record says so. A cancellation is told from a
/// failure by the call's own token, the way the run recorder does (the same rule as
/// <see cref="OperationCancellation.IsFailure"/>).
/// </para>
/// <para>
/// <strong>A call that reported a measurement is stored when it ends.</strong> Its row is written to the store before
/// the result goes back to the loop, so the one wait this layer adds is that write, and only for such a call. The
/// amount a tool reports is money the provider has billed; a run that does not stream wrote its rows when it closed,
/// so a process that died before that left the amount in no row, and the closer that counts the run found nothing
/// (<c>InterruptedRunQuotaWriter</c>). The row is kept in the ledger first (<see cref="ToolCallLedger.Record"/>), so the
/// run recorder that reads the call later writes its events and not a second row. The write is not cancelled with the
/// call or the run: the work was done. A write that fails closes the run's record, as any record write does
/// (<see cref="RunEventWriter"/>), and the call and the run go on. A call that reported nothing is written when the run
/// closes, as before.
/// </para>
/// <para>
/// The ledger and the call identity are both read in the synchronous part of the call, from
/// <see cref="TraconRunContext.Current"/> and <see cref="FunctionInvokingChatClient.CurrentContext"/>. Neither is
/// written here: a layer in the chain does not open a scope (an ambient value written in a helper does not flow
/// back to its caller). With no ledger (a call outside a recorded run) or no call identity (a call outside the
/// tool-call loop) the layer is a pass-through.
/// </para>
/// <para>
/// Internal, unlike its public siblings in the chain, for the reason <see cref="ExplainedFailureAIFunction"/>
/// gives: a consumer never builds or configures it.
/// </para>
/// </remarks>
/// <param name="innerFunction">The tool to wrap.</param>
internal sealed class CallRecordingAIFunction(AIFunction innerFunction)
    : DelegatingAIFunction(innerFunction)
{
    /// <inheritdoc />
    protected override async ValueTask<object?> InvokeCoreAsync(
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        // 🚨 Before any gate decides: the refusal the session holds for this call is moved to the run's ledger, so it ends with
        // the call whichever gate decides it. A gate that refused first used to leave the session's copy for ever. This
        // changes no result; only where the refusal is kept.
        ToolGateRefusals.Claim(FunctionInvokingChatClient.CurrentContext?.CallContent.CallId, Name);

        var run = TraconRunContext.Current;

        if (run?.ToolCalls is not { } ledger ||
            FunctionInvokingChatClient.CurrentContext?.CallContent is not { CallId: { Length: > 0 } } call ||
            ledger.Begin(call) is not { } entry)
        {
            return await base.InvokeCoreAsync(arguments, cancellationToken).ConfigureAwait(false);
        }

        object? result;

        try
        {
            result = await base.InvokeCoreAsync(arguments, cancellationToken).ConfigureAwait(false);
        }
        // The call's own cancellation leaves the entry open: the run ended before the result arrived.
        catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
        {
            ledger.Fail(entry, ex);

            // A call that failed after it reported an amount spent it all the same.
            await StoreIfMeasuredAsync(run, ledger, entry, call).ConfigureAwait(false);

            throw;
        }

        ledger.Settle(entry, result);

        await StoreIfMeasuredAsync(run, ledger, entry, call).ConfigureAwait(false);

        return result;
    }

    /// <summary>Writes the row of a call that ended, when the call reported a measurement.</summary>
    /// <param name="run">The run's scope, read in the synchronous part of the call; only read here.</param>
    /// <param name="ledger">The run's ledger.</param>
    /// <param name="entry">The call's entry, settled or failed.</param>
    /// <param name="call">The model's call.</param>
    /// <returns>A task that completes when the row is in the store, or at once when there is none to write.</returns>
    private static async ValueTask StoreIfMeasuredAsync(
        AgentRunScope run,
        ToolCallLedger ledger,
        ToolCallLedger.Entry entry,
        FunctionCallContent call)
    {
        // Most calls report nothing: they keep the path they always had and add no store write.
        if (run.Writer is not { } writer || run.ToolUsage is not { } usage || !usage.Holds(call.CallId))
        {
            return;
        }

        var record = ledger.Record(
            entry,
            settled => ToolInvocationRecords.Create(
                run.RunId,
                call.Name,
                call.CallId,
                source: null,
                ToolInvocationRecords.FormatArguments(call),
                settled.Result,
                settled.Failure,
                settled.Duration,
                settled.EndedAtUtc!.Value,
                run.TenantId,
                usage,
                run.ToolAuthorization,
                run.ToolExplainedFailures));

        if (record is null)
        {
            return;
        }

        // Not the call's token and not the run's: the provider billed the work, and a run cancelled one line later keeps
        // the row. A failure is swallowed by the writer, which closes the run's record.
        await writer.RecordToolInvocationAsync(record, CancellationToken.None).ConfigureAwait(false);
    }
}
