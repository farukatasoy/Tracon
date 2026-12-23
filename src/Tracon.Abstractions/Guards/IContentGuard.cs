namespace Tracon;

/// <summary>
/// The extension point that inspects content going to and coming from the model.
/// </summary>
/// <remarks>
/// <para>
/// A guard is <strong>opt-in</strong>: <c>AddTracon()</c> alone registers no
/// <see cref="IContentGuard"/>. If no guard is registered, neither this kind nor
/// <see cref="IMediaContentGuard"/>, the inspection wrapper is <strong>not added</strong>
/// to the model pipeline, and the cost is exactly zero — not even a single flag check runs.
/// This interface reads text only; binary content goes to <see cref="IMediaContentGuard"/>.
/// </para>
/// <para>
/// Registration uses <c>TryAddEnumerable</c>; multiple guards run in sequence
/// and <strong>the strictest decision wins</strong>
/// (<see cref="ContentGuardAction.Block"/> &gt;
/// <see cref="ContentGuardAction.Mask"/> &gt; <see cref="ContentGuardAction.Allow"/>).
/// A "first decision wins" rule tied to registration order was not chosen:
/// <c>TryAddEnumerable</c> order is not guaranteed, and a security decision
/// must not change based on order.
/// </para>
/// <para>
/// A guard runs directly above the provider's own chat client, which places
/// it <strong>inside</strong> the tool-call loop: a blocked request never
/// reaches the network (no money is spent), blocking does not trip the
/// circuit breaker (repeatedly blocked requests do not shut down the
/// provider), and — the reason for this exact position — <em>every</em> turn
/// of the loop is inspected. A tool result re-enters the model on the second
/// turn, and that is the most common path for prompt injection; a guard
/// placed outside the loop would never see it.
/// </para>
/// <para>
/// A guard is <em>a control, not an observability tool.</em> The
/// "observability must not break functionality" rule does NOT apply here:
/// if this method throws, the run fails. Content that cannot be inspected is
/// never let through.
/// </para>
/// <para>
/// The implementation is on the <strong>hot path</strong> and runs on every
/// model call. It is expected not to allocate a new string when there is no match.
/// </para>
/// <para>
/// An exception the guard throws fails the run: it reaches the caller as <see cref="TraconContentGuardException"/>
/// (error type <c>content_guard_failed</c>), and no model fallback link is tried. The run record and the response
/// carry the exception's message only when it is a <see cref="TraconException"/>, so write no content into such a
/// message. Any other message is left out of them and out of the log; write it to your own log if you need it.
/// </para>
/// </remarks>
public interface IContentGuard
{
    /// <summary>
    /// The guard's name. This name is written to the audit trail and the run event.
    /// </summary>
    string Name { get; }

    /// <summary>Inspects the content.</summary>
    /// <param name="context">The inspection context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The decision. Returns <see cref="ContentGuardResult.Allow"/> when the
    /// content passes unchanged; this path allocates nothing.
    /// </returns>
    ValueTask<ContentGuardResult> InspectAsync(
        ContentGuardContext context,
        CancellationToken cancellationToken = default);
}
