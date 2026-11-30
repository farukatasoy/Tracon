namespace Tracon;

/// <summary>
/// Told that a voice conversation has ended, after its record was written and its connection was closed.
/// </summary>
/// <remarks>
/// <para>
/// The extension point for work that needs the outcome of a conversation: its transcript, an evaluation of it, its cost. The
/// record of the conversation is already in <see cref="IVoiceSessionStore"/> when <see cref="OnEndedAsync"/> runs, so the work
/// starts from this call and not from a wait or a poll after the client read <c>ended</c>.
/// </para>
/// <para>
/// <strong>A failure on the way is in the record, not in the end reason.</strong> A turn that a provider, the model or the
/// run failed sends <c>error</c> and keeps the connection open, so a conversation the failure cut short usually ends with
/// <see cref="VoiceSessionEndReason.Client"/> when the user leaves. <see cref="VoiceSessionRecord.FailedTurns"/> counts those
/// turns: an evaluation that should not judge a conversation a failure spoiled reads it first.
/// </para>
/// <para>
/// <strong>When it is called.</strong> Once for each conversation, after the socket was closed (the client is never kept
/// waiting for it) and after the closing record was written. Both kinds of conversation call it: the conversation Tracon
/// runs itself (<c>UseVoiceConversation</c>) and a provider-hosted live session (<c>UseLiveVoice</c>). Only the closing
/// record is announced: the record a live session writes when it opens does not call the observer. A conversation whose
/// record could not be written is announced as well, with <see cref="VoiceSessionEnded.RecordSaved"/> set to
/// <see langword="false"/>: that the conversation is over does not depend on the store. A conversation whose record could
/// not even be built (a speech provider whose name throws) is not announced, and a live session that fails to open is: it
/// ends with the end reason <see cref="VoiceSessionEndReason.Error"/> although its opening record was never written.
/// </para>
/// <para>
/// <strong>Queue the work and return.</strong> Hand the work to a queue or a background service and return; do not run the
/// work itself inside the call. Every observer is given ten seconds, together, and a call that blocks before it returns a
/// task counts against them like one that never completes. A call that is still running when they pass is no longer awaited
/// and its cancellation token is cancelled; Tracon logs it and goes on. The conversation Tracon runs awaits the calls before
/// its connection handler returns, so the slot it holds for its tenant stays taken until they return. A live session starts
/// them in the background: its close (including <c>DELETE</c>) answers once the record is written, and a host that stops
/// waits for the calls that are still running, ten seconds in all, however many sessions it closes.
/// </para>
/// <para>
/// <strong>An observer never changes how a conversation ends.</strong> An observer that throws or that does not return in time
/// is logged and the other observers are called all the same: the client's close, the record and the other observers are not
/// affected. Delivery is <c>best-effort</c>: an observer that was not called (the process was killed before the conversation
/// ended) is not called later, and Tracon does not call it again after a failure.
/// </para>
/// <para>
/// <strong>Lifetime:</strong> register any number of observers; each is resolved once and is a <c>singleton</c> that serves
/// every conversation of every tenant at once, so an implementation must be thread-safe. A scoped or transient registration is
/// not supported.
/// </para>
/// <para>
/// <strong>Tenant:</strong> the <c>expected tenant</c> is the one on <see cref="VoiceSessionEnded.Record"/>
/// (<see cref="VoiceSessionRecord.TenantId"/>); read it from there and not from an ambient value, and tell the tenants
/// apart in your own code, because one instance sees the conversations of all of them.
/// </para>
/// <para>
/// There is no default observer: nothing is registered until the host registers one.
/// </para>
/// <example>
/// A host registers the channel and this observer as singletons (<c>AddSingleton&lt;IVoiceSessionObserver,
/// EvaluateConversationObserver&gt;()</c>) and reads the channel from a background service:
/// <code>
/// public sealed class EvaluateConversationObserver(System.Threading.Channels.Channel&lt;VoiceSessionEnded&gt; queue) : IVoiceSessionObserver
/// {
///     public ValueTask OnEndedAsync(VoiceSessionEnded ended, CancellationToken cancellationToken = default)
///         => queue.Writer.WriteAsync(ended, cancellationToken);
/// }
/// </code>
/// </example>
/// </remarks>
public interface IVoiceSessionObserver
{
    /// <summary>Called once when a voice conversation has ended.</summary>
    /// <param name="ended">The conversation's closing record and whether the store holds it.</param>
    /// <param name="cancellationToken">
    /// Cancelled when the ten seconds an observer is given have passed. It does not follow the client's connection, which is
    /// already closed, or the request that opened it.
    /// </param>
    /// <returns>The completion task.</returns>
    ValueTask OnEndedAsync(VoiceSessionEnded ended, CancellationToken cancellationToken = default);
}

/// <summary>What an <see cref="IVoiceSessionObserver"/> is told when a voice conversation ends.</summary>
public sealed record VoiceSessionEnded
{
    /// <summary>
    /// The conversation's closing record: when it ended, why (<see cref="VoiceSessionRecord.EndReason"/>), its turns and its
    /// cost. It carries the tenant the conversation belonged to.
    /// </summary>
    public required VoiceSessionRecord Record { get; init; }

    /// <summary>
    /// Whether <see cref="IVoiceSessionStore"/> accepted <see cref="Record"/>. <see langword="false"/> when the store threw:
    /// the record exists only here, and reading it back from the store finds the earlier version or nothing.
    /// </summary>
    public required bool RecordSaved { get; init; }
}
