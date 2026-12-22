namespace Tracon;

/// <summary>
/// Keeps the map between a Tracon attachment and the copy of it a model provider holds, so that the attachment is
/// uploaded once and every later model call names the copy.
/// </summary>
/// <remarks>
/// <para>
/// <strong>A row is the only record of a copy at a provider.</strong> An implementation never removes a row while the
/// copy may still exist: <see cref="RemoveAsync"/> is called once the copy is gone (Tracon deleted it, or the provider's
/// own expiry passed), and <see cref="ReleaseAsync"/> removes only a row whose upload produced nothing.
/// "Gone" is what the provider tells the key that uploaded the copy, and for a refused copy not even that is proof.
/// One case cannot be told apart: a key behind the same configuration name that moved to another account before any
/// call named the copy. Its "not found" counts, and the copy stays in the old account until it expires there.
/// </para>
/// <para>
/// <strong>A row holds no secret.</strong> The credential a copy was uploaded with is named by its scope and, for a
/// tenant's own key, by the revision of the tenant's provider binding. Neither the key nor anything derived from it is
/// stored.
/// </para>
/// <para>
/// <strong>A row is current or retired.</strong> At most one current row exists for a tenant, attachment, provider,
/// credential scope and address. A retired row is never reused; it waits for its copy to be deleted.
/// </para>
/// <para>
/// <strong>Claims are atomic.</strong> Two callers that claim one key at the same time get at most one
/// <see cref="ProviderFileClaimOutcome.Claimed"/>, and two collectors never claim one row within its lease. An
/// implementation reads the time from one clock shared by every instance (a database clock).
/// </para>
/// <para>
/// <strong>Tenant behavior:</strong> the expected tenant is a parameter of every member that acts on one row; only
/// <see cref="ClaimOrphansAsync"/> is host-wide.
/// </para>
/// <para>
/// <strong>Delivery:</strong> a copy is deleted at-least-once. A collector that stops after a delete and before
/// <see cref="RemoveAsync"/> is followed by another, after the lease, whose delete finds nothing.
/// </para>
/// <para>
/// <strong>DI lifetime:</strong> singleton. Tracon registers its default with <c>TryAdd</c> semantics, so a
/// consumer's registration wins.
/// </para>
/// </remarks>
public interface IProviderFileStore
{
    /// <summary>Returns the ready copy of a key, or claims the key for an upload.</summary>
    /// <param name="key">The tenant, attachment, provider, credential and address of the copy.</param>
    /// <param name="uploadLease">
    /// How long the claim of an upload holds. After it, another caller takes the upload over. A lease of zero ends at
    /// once.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <see cref="ProviderFileClaimOutcome.Ready"/> with the current row when its copy can be used;
    /// <see cref="ProviderFileClaimOutcome.Claimed"/> with a new row when the caller must upload;
    /// <see cref="ProviderFileClaimOutcome.Busy"/> when another caller's upload lease holds.
    /// </returns>
    /// <remarks>
    /// A current row is reused only when its credential revision equals the key's and its copy does not expire within
    /// the next hour; a current upload is waited for only under the same revision. Any other current row is retired, and
    /// a new row is claimed.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    ValueTask<ProviderFileClaim> ClaimAsync(
        ProviderFileKey key,
        TimeSpan uploadLease,
        CancellationToken cancellationToken = default);

    /// <summary>Records the copy an upload produced.</summary>
    /// <param name="tenantId">The tenant of the row.</param>
    /// <param name="id">The row a claim returned.</param>
    /// <param name="providerFileId">The provider's identifier of the copy.</param>
    /// <param name="expiresAt">When the provider deletes the copy on its own; <see langword="null"/> when it does not.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <see langword="true"/> when the copy is recorded (a retired row records it too, so that it can be deleted);
    /// <see langword="false"/> when the row no longer exists, or already records a copy, and the caller must delete the
    /// copy it made.
    /// </returns>
    ValueTask<bool> CompleteAsync(
        string tenantId,
        Guid id,
        string providerFileId,
        DateTimeOffset? expiresAt,
        CancellationToken cancellationToken = default);

    /// <summary>Gives a row up.</summary>
    /// <param name="tenantId">The tenant of the row.</param>
    /// <param name="id">The row.</param>
    /// <param name="stale">
    /// <see langword="false"/> when an upload failed: a row that records no copy is removed.
    /// <see langword="true"/> when the provider refused a call that named the copy: the row is retired and marked
    /// <see cref="ProviderFileState.Refused"/>, so that its copy is deleted.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the row is released.</returns>
    ValueTask ReleaseAsync(string tenantId, Guid id, bool stale, CancellationToken cancellationToken = default);

    /// <summary>Claims rows whose copy may need deleting, across every tenant.</summary>
    /// <param name="limit">The largest number of rows to claim.</param>
    /// <param name="lease">How long no other collector claims the same rows.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The claimed rows: retired rows, rows whose copy has expired, and rows whose attachment no longer exists as far as
    /// the store can tell. The longest-unclaimed rows come first.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The collector checks the attachment with <see cref="IAttachmentStore"/> before it deletes the copy of a row that
    /// is neither retired nor expired, so a store may return a row whose attachment still exists; it must not leave out
    /// one whose attachment is gone.
    /// </para>
    /// <para>
    /// Not returned: a row under an unexpired upload lease, a row already claimed within its lease, and an
    /// <see cref="ProviderFileState.Abandoned"/> row whose copy has not expired.
    /// </para>
    /// <para>This is a host-wide maintenance read: it is not filtered by tenant.</para>
    /// </remarks>
    ValueTask<IReadOnlyList<ProviderFileRecord>> ClaimOrphansAsync(
        int limit,
        TimeSpan lease,
        CancellationToken cancellationToken = default);

    /// <summary>Removes a row whose copy no longer exists.</summary>
    /// <param name="tenantId">The tenant of the row.</param>
    /// <param name="id">The row.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the row is removed.</returns>
    ValueTask RemoveAsync(string tenantId, Guid id, CancellationToken cancellationToken = default);

    /// <summary>Records that a copy could not be deleted.</summary>
    /// <param name="tenantId">The tenant of the row.</param>
    /// <param name="id">The row.</param>
    /// <param name="reason">Why, with no secret and no provider text.</param>
    /// <param name="retryDelay">How long before a collector claims the row again.</param>
    /// <param name="maxAttempts">The attempt count at which the row becomes <see cref="ProviderFileState.Abandoned"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The row's state after the write; <see langword="null"/> when the row no longer exists.</returns>
    ValueTask<ProviderFileState?> RecordDeleteFailureAsync(
        string tenantId,
        Guid id,
        string reason,
        TimeSpan retryDelay,
        int maxAttempts,
        CancellationToken cancellationToken = default);
}

/// <summary>Names one copy of an attachment at a provider.</summary>
public sealed record ProviderFileKey
{
    /// <summary>Gets the tenant the attachment belongs to.</summary>
    public required string TenantId { get; init; }

    /// <summary>Gets the attachment.</summary>
    public required Guid AttachmentId { get; init; }

    /// <summary>Gets the name of the model provider that holds the copy.</summary>
    public required string Provider { get; init; }

    /// <summary>Gets which credential uploaded the copy.</summary>
    public required ProviderCredentialScope CredentialScope { get; init; }

    /// <summary>
    /// Gets the time the tenant's provider binding was last written, to the millisecond; <see langword="null"/> for the
    /// credential set up at start.
    /// </summary>
    public DateTimeOffset? CredentialRevision { get; init; }

    /// <summary>Gets the provider address the copy lives at, without user information or a query.</summary>
    public required string Endpoint { get; init; }
}

/// <summary>A copy of an attachment at a provider, as the store records it.</summary>
public sealed record ProviderFileRecord
{
    /// <summary>Gets the row's identifier.</summary>
    public required Guid Id { get; init; }

    /// <summary>Gets what the row names.</summary>
    public required ProviderFileKey Key { get; init; }

    /// <summary>Gets the provider's identifier of the copy; <see langword="null"/> while no upload has finished.</summary>
    public string? ProviderFileId { get; init; }

    /// <summary>Gets the state of the copy.</summary>
    public required ProviderFileState State { get; init; }

    /// <summary>Gets a value indicating whether the row is retired: it is never reused and its copy is to be deleted.</summary>
    public required bool IsRetired { get; init; }

    /// <summary>Gets when the row was written.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Gets when the provider deletes the copy on its own; <see langword="null"/> when it does not.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Gets how many deletes of the copy have failed.</summary>
    public int DeleteAttempts { get; init; }
}

/// <summary>The answer to <see cref="IProviderFileStore.ClaimAsync"/>.</summary>
public sealed record ProviderFileClaim
{
    /// <summary>Gets what the caller may do.</summary>
    public required ProviderFileClaimOutcome Outcome { get; init; }

    /// <summary>Gets the row: the ready one, the caller's new one, or the one another caller holds.</summary>
    public required ProviderFileRecord Record { get; init; }
}

/// <summary>What a claim of a provider file allows.</summary>
public enum ProviderFileClaimOutcome
{
    /// <summary>The copy exists and can be named.</summary>
    Ready = 0,

    /// <summary>The caller holds the upload of a new copy.</summary>
    Claimed = 1,

    /// <summary>Another caller is uploading; send the bytes instead.</summary>
    Busy = 2,
}

/// <summary>The state of a copy at a provider.</summary>
public enum ProviderFileState
{
    /// <summary>An upload is under way, or one produced nothing.</summary>
    Uploading = 0,

    /// <summary>The copy exists.</summary>
    Ready = 1,

    /// <summary>Deleting the copy failed too often; it is left for an operator until it expires.</summary>
    Abandoned = 2,

    /// <summary>
    /// The provider refused a call that named the copy. The row is retired, and "not found" does not prove the copy
    /// gone: the key may belong to another account now.
    /// </summary>
    Refused = 3,
}

/// <summary>Which credential uploaded a copy.</summary>
public enum ProviderCredentialScope
{
    /// <summary>The key the provider was set up with.</summary>
    Setup = 0,

    /// <summary>A tenant's own key.</summary>
    Tenant = 1,
}
