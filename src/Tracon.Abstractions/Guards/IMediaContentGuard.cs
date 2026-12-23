namespace Tracon;

/// <summary>
/// The extension point that inspects binary content going to and coming from the model: images, audio, documents.
/// </summary>
/// <remarks>
/// <para>
/// The sibling of <see cref="IContentGuard"/>, which reads text only. A guard is <strong>opt-in</strong>: with no
/// <see cref="IContentGuard"/> and no <see cref="IMediaContentGuard"/> registered, the inspection wrapper is not added
/// to the model pipeline. Registering a media guard adds the wrapper; it inspects the directions that
/// <c>Tracon:ContentGuard:InspectInput</c> and <c>Tracon:ContentGuard:InspectOutput</c> turn on.
/// </para>
/// <para>
/// The pipeline passes the bytes of every <c>DataContent</c> that a model call carries: the content of a message (system
/// messages included), the content blocks of a tool result and of a hosted tool result, and a <c>data:</c> address. An
/// attachment is resolved to its bytes before the guard runs. A reference to an external address or to a file the provider
/// holds carries no bytes, so no guard sees it.
/// </para>
/// <para>
/// <strong>The decision is block or allow.</strong> Bytes cannot be masked, so a
/// <see cref="ContentGuardAction.Mask"/> result blocks the content the same as <see cref="ContentGuardAction.Block"/>.
/// Multiple guards run in registration order and the first one that does not allow the content stops the run.
/// </para>
/// <para>
/// A guard is a control, not an observability tool: if this method throws, the run fails. Content that cannot be
/// inspected is never let through. A guard that has no opinion on a media type returns
/// <see cref="ContentGuardResult.Allow"/>.
/// </para>
/// <para>
/// Registered as a <strong>singleton</strong>, so an implementation must be safe to call concurrently. The context
/// carries the run's tenant in <see cref="MediaGuardContext.TenantId"/>, the ambient tenant outside a run; a guard that
/// caches decisions keys them by it. <strong>No delivery guarantee applies</strong>: the same bytes can be inspected again
/// on every model call that carries them, so a guard that calls a remote service should cache what it allowed.
/// </para>
/// <para>
/// An exception the guard throws fails the run: it reaches the caller as <see cref="TraconContentGuardException"/>
/// (error type <c>content_guard_failed</c>), and no model fallback link is tried. The run record and the response
/// carry the exception's message only when it is a <see cref="TraconException"/>, so write no content into such a
/// message. Any other message is left out of them and out of the log; write it to your own log if you need it.
/// </para>
/// </remarks>
public interface IMediaContentGuard
{
    /// <summary>
    /// The guard's name. This name is written to the audit trail and the run event.
    /// </summary>
    string Name { get; }

    /// <summary>Inspects the content.</summary>
    /// <param name="context">The inspection context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <see cref="ContentGuardResult.Allow"/> to let the content through; any other result blocks it. The rule name and the
    /// reason of the result MUST NOT carry the content.
    /// </returns>
    ValueTask<ContentGuardResult> InspectAsync(
        MediaGuardContext context,
        CancellationToken cancellationToken = default);
}
