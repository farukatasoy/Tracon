namespace Tracon;

/// <summary>
/// Persistent queue for user messages injected into running agent runs.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Tenant behavior — expected tenant.</strong> No member reads
/// <c>ITenantContext</c>; callers pass the expected tenant identifier explicitly so
/// background execution and multi-instance workers always stay scoped to the
/// run's own tenant.
/// </para>
/// <para>
/// <strong>Lifetime — singleton.</strong> One store instance is shared across
/// concurrent requests and executing runs; implementations must be thread-safe
/// and must not capture scoped services.
/// </para>
/// <para>
/// <strong>Delivery semantics — at-least-once across fallback and continuation, single claim per row.</strong>
/// <see cref="ClaimPendingAsync"/> is atomic so a row claimed by one call is never returned by
/// another; delivery to the model is best-effort on the run's next model call, and a row left
/// unclaimed when the run ends reads as expired.
/// </para>
/// </remarks>
public interface IRunInjectionStore
{
    /// <summary>
    /// Enqueues a pending injection if the run has fewer than
    /// <see cref="RunInjection.MaxPendingPerRun"/> pending rows.
    /// </summary>
    /// <param name="injection">The injection to store. <see cref="RunInjection.DeliveredAt"/> must be <see langword="null"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <see langword="true"/> when the row was stored; <see langword="false"/> when
    /// the pending limit for the run is already reached.
    /// </returns>
    ValueTask<bool> EnqueueAsync(RunInjection injection, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically marks every pending injection for the specified runs and tenant
    /// as delivered at <paramref name="at"/> and returns the claimed rows in
    /// acceptance order.
    /// </summary>
    /// <param name="tenantId">The tenant that owns the runs.</param>
    /// <param name="runIds">The run identifiers to claim from (the current run and any continued ancestors).</param>
    /// <param name="at">The delivery timestamp written to <see cref="RunInjection.DeliveredAt"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The rows claimed by this call, ordered by acceptance time then identifier.</returns>
    ValueTask<IReadOnlyList<RunInjection>> ClaimPendingAsync(
        string tenantId,
        IReadOnlyList<Guid> runIds,
        DateTimeOffset at,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists every injection recorded for the specified run and tenant in acceptance order.
    /// </summary>
    /// <param name="tenantId">The tenant that owns the run.</param>
    /// <param name="runId">The run identifier.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The injections for the run, ordered by acceptance time then identifier.</returns>
    ValueTask<IReadOnlyList<RunInjection>> ListAsync(
        string tenantId,
        Guid runId,
        CancellationToken cancellationToken = default);
}
