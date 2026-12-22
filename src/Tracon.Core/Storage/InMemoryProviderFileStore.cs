namespace Tracon;

/// <summary>
/// The in-process <see cref="IProviderFileStore"/>: one instance, lost with the process.
/// </summary>
/// <remarks>
/// A lost map leaves the copies it named at the provider; the provider's own expiry removes them. A store over a
/// database keeps them collectable across restarts.
/// </remarks>
internal sealed class InMemoryProviderFileStore : IProviderFileStore
{
    /// <summary>A copy that expires within this time is not reused.</summary>
    internal static readonly TimeSpan ReuseMargin = TimeSpan.FromHours(1);

    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Row> _rows = [];
    private readonly IAttachmentStore _attachments;
    private readonly TimeProvider _clock;

    /// <summary>Creates a new store.</summary>
    /// <param name="attachments">Tells whether an attachment still exists.</param>
    /// <param name="timeProvider">The clock of leases and expiry; <see cref="TimeProvider.System"/> when omitted.</param>
    public InMemoryProviderFileStore(IAttachmentStore attachments, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(attachments);

        _attachments = attachments;
        _clock = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public ValueTask<ProviderFileClaim> ClaimAsync(
        ProviderFileKey key,
        TimeSpan uploadLease,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(key.Provider, nameof(key));
        ArgumentException.ThrowIfNullOrWhiteSpace(key.Endpoint, nameof(key));
        cancellationToken.ThrowIfCancellationRequested();

        key = key with { TenantId = AmbientTenantScope.Normalize(key.TenantId) };

        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            var current = _rows.Values.FirstOrDefault(row => !row.Retired && SameSlot(row.Key, key));

            if (current is not null)
            {
                var sameRevision = current.Key.CredentialRevision == key.CredentialRevision;

                if (sameRevision && current.State == ProviderFileState.Ready
                    && !(current.ExpiresAt <= now + ReuseMargin))
                {
                    return Answer(ProviderFileClaimOutcome.Ready, current);
                }

                if (sameRevision && current.State == ProviderFileState.Uploading && current.ClaimedUntil > now)
                {
                    return Answer(ProviderFileClaimOutcome.Busy, current);
                }

                current.Retired = true;
            }

            var claimed = new Row
            {
                Id = Guid.NewGuid(),
                Key = key,
                CreatedAt = now,
                ClaimedUntil = now + uploadLease,
            };

            _rows.Add(claimed.Id, claimed);

            return Answer(ProviderFileClaimOutcome.Claimed, claimed);
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> CompleteAsync(
        string tenantId,
        Guid id,
        string providerFileId,
        DateTimeOffset? expiresAt,
        CancellationToken cancellationToken = default)
    {
        tenantId = AmbientTenantScope.Normalize(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerFileId);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (Find(tenantId, id) is not { ProviderFileId: null } row)
            {
                return ValueTask.FromResult(false);
            }

            row.ProviderFileId = providerFileId;
            row.ExpiresAt = expiresAt;
            row.ClaimedUntil = null;

            if (row.State == ProviderFileState.Uploading)
            {
                row.State = ProviderFileState.Ready;
            }

            return ValueTask.FromResult(true);
        }
    }

    /// <inheritdoc />
    public ValueTask ReleaseAsync(string tenantId, Guid id, bool stale, CancellationToken cancellationToken = default)
    {
        tenantId = AmbientTenantScope.Normalize(tenantId);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (Find(tenantId, id) is { } row)
            {
                if (stale)
                {
                    row.Retired = true;

                    if (row.State == ProviderFileState.Ready)
                    {
                        row.State = ProviderFileState.Refused;
                    }
                }
                else if (row.ProviderFileId is null)
                {
                    _rows.Remove(row.Id);
                }
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ProviderFileRecord>> ClaimOrphansAsync(
        int limit,
        TimeSpan lease,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        cancellationToken.ThrowIfCancellationRequested();

        List<(Guid Id, ProviderFileKey Key, bool Collectable)> candidates;

        lock (_gate)
        {
            var now = _clock.GetUtcNow();

            candidates =
            [
                .. _rows.Values
                    .Where(row => IsUnclaimed(row, now))
                    .OrderBy(static row => row.ClaimedUntil ?? row.CreatedAt)
                    .Select(row => (row.Id, row.Key, row.Retired || row.ExpiresAt <= now)),
            ];
        }

        var chosen = new List<Guid>(Math.Min(limit, candidates.Count));

        foreach (var (id, key, collectable) in candidates)
        {
            if (chosen.Count >= limit)
            {
                break;
            }

            if (collectable
                || await _attachments.GetAsync(key.TenantId, key.AttachmentId, cancellationToken).ConfigureAwait(false) is null)
            {
                chosen.Add(id);
            }
        }

        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            var records = new List<ProviderFileRecord>(chosen.Count);

            foreach (var id in chosen)
            {
                // Another collector may have taken it while the attachments were read.
                if (!_rows.TryGetValue(id, out var row) || !IsUnclaimed(row, now))
                {
                    continue;
                }

                row.ClaimedUntil = now + lease;
                records.Add(row.ToRecord());
            }

            return records;
        }
    }

    /// <inheritdoc />
    public ValueTask RemoveAsync(string tenantId, Guid id, CancellationToken cancellationToken = default)
    {
        tenantId = AmbientTenantScope.Normalize(tenantId);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (Find(tenantId, id) is { } row)
            {
                _rows.Remove(row.Id);
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<ProviderFileState?> RecordDeleteFailureAsync(
        string tenantId,
        Guid id,
        string reason,
        TimeSpan retryDelay,
        int maxAttempts,
        CancellationToken cancellationToken = default)
    {
        tenantId = AmbientTenantScope.Normalize(tenantId);
        ArgumentNullException.ThrowIfNull(reason);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (Find(tenantId, id) is not { } row)
            {
                return ValueTask.FromResult<ProviderFileState?>(null);
            }

            row.DeleteAttempts++;
            row.ClaimedUntil = _clock.GetUtcNow() + retryDelay;

            if (row.DeleteAttempts >= maxAttempts)
            {
                row.State = ProviderFileState.Abandoned;
            }

            return ValueTask.FromResult<ProviderFileState?>(row.State);
        }
    }

    private static bool SameSlot(ProviderFileKey left, ProviderFileKey right)
        => string.Equals(left.TenantId, right.TenantId, StringComparison.Ordinal)
            && left.AttachmentId == right.AttachmentId
            && string.Equals(left.Provider, right.Provider, StringComparison.Ordinal)
            && left.CredentialScope == right.CredentialScope
            && string.Equals(left.Endpoint, right.Endpoint, StringComparison.Ordinal);

    // An abandoned copy is left alone until the provider has removed it itself.
    private static bool IsUnclaimed(Row row, DateTimeOffset now)
        => !(row.ClaimedUntil > now)
            && (row.State != ProviderFileState.Abandoned || row.ExpiresAt <= now);

    private static ValueTask<ProviderFileClaim> Answer(ProviderFileClaimOutcome outcome, Row row)
        => ValueTask.FromResult(new ProviderFileClaim { Outcome = outcome, Record = row.ToRecord() });

    // The tenant is already folded by the caller.
    private Row? Find(string tenantId, Guid id)
        => _rows.TryGetValue(id, out var row) && string.Equals(row.Key.TenantId, tenantId, StringComparison.Ordinal)
            ? row
            : null;

    private sealed class Row
    {
        public required Guid Id { get; init; }

        public required ProviderFileKey Key { get; init; }

        public required DateTimeOffset CreatedAt { get; init; }

        public string? ProviderFileId { get; set; }

        public ProviderFileState State { get; set; }

        public bool Retired { get; set; }

        public DateTimeOffset? ExpiresAt { get; set; }

        public DateTimeOffset? ClaimedUntil { get; set; }

        public int DeleteAttempts { get; set; }

        public ProviderFileRecord ToRecord()
            => new()
            {
                Id = Id,
                Key = Key,
                ProviderFileId = ProviderFileId,
                State = State,
                IsRetired = Retired,
                CreatedAt = CreatedAt,
                ExpiresAt = ExpiresAt,
                DeleteAttempts = DeleteAttempts,
            };
    }
}
