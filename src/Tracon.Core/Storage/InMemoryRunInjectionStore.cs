namespace Tracon;

/// <summary>
/// Thread-safe in-memory implementation of <see cref="IRunInjectionStore"/>.
/// </summary>
internal sealed class InMemoryRunInjectionStore : IRunInjectionStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(string TenantId, Guid RunId), List<RunInjection>> _byRun = [];

    /// <inheritdoc />
    public ValueTask<bool> EnqueueAsync(RunInjection injection, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(injection);
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(injection.TenantId))
        {
            throw new ArgumentException("The tenant id must not be empty.", nameof(injection));
        }

        if (injection.Id == Guid.Empty)
        {
            throw new ArgumentException("The injection id must not be empty.", nameof(injection));
        }

        if (injection.RunId == Guid.Empty)
        {
            throw new ArgumentException("The run id must not be empty.", nameof(injection));
        }

        if (injection.DeliveredAt is not null)
        {
            throw new ArgumentException("A newly enqueued injection must not already have DeliveredAt set.", nameof(injection));
        }

        var tenantId = AmbientTenantScope.Normalize(injection.TenantId);

        lock (_gate)
        {
            var key = (tenantId, injection.RunId);

            if (!_byRun.TryGetValue(key, out var list))
            {
                list = [];
                _byRun[key] = list;
            }

            var pendingCount = 0;

            foreach (var existing in list)
            {
                if (existing.DeliveredAt is null)
                {
                    pendingCount++;
                }
            }

            if (pendingCount >= RunInjection.MaxPendingPerRun)
            {
                return ValueTask.FromResult(false);
            }

            list.Add(injection);
            return ValueTask.FromResult(true);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<RunInjection>> ClaimPendingAsync(
        string tenantId,
        IReadOnlyList<Guid> runIds,
        DateTimeOffset at,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentNullException.ThrowIfNull(runIds);
        cancellationToken.ThrowIfCancellationRequested();
        tenantId = AmbientTenantScope.Normalize(tenantId);

        if (runIds.Count == 0)
        {
            return ValueTask.FromResult<IReadOnlyList<RunInjection>>([]);
        }

        List<RunInjection>? claimed = null;

        lock (_gate)
        {
            var seenRuns = new HashSet<Guid>();

            foreach (var runId in runIds)
            {
                if (!seenRuns.Add(runId) || !_byRun.TryGetValue((tenantId, runId), out var list))
                {
                    continue;
                }

                for (var index = 0; index < list.Count; index++)
                {
                    var row = list[index];

                    if (row.DeliveredAt is not null)
                    {
                        continue;
                    }

                    var updated = row with { DeliveredAt = at };
                    list[index] = updated;
                    (claimed ??= []).Add(updated);
                }
            }
        }

        if (claimed is null)
        {
            return ValueTask.FromResult<IReadOnlyList<RunInjection>>([]);
        }

        claimed.Sort(CompareAcceptanceOrder);
        return ValueTask.FromResult<IReadOnlyList<RunInjection>>(claimed);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<RunInjection>> ListAsync(
        string tenantId,
        Guid runId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        cancellationToken.ThrowIfCancellationRequested();
        tenantId = AmbientTenantScope.Normalize(tenantId);

        lock (_gate)
        {
            if (!_byRun.TryGetValue((tenantId, runId), out var list) || list.Count == 0)
            {
                return ValueTask.FromResult<IReadOnlyList<RunInjection>>([]);
            }

            var copy = list.ToList();
            copy.Sort(CompareAcceptanceOrder);
            return ValueTask.FromResult<IReadOnlyList<RunInjection>>(copy);
        }
    }

    private static int CompareAcceptanceOrder(RunInjection left, RunInjection right)
    {
        var timeCompare = left.CreatedAt.CompareTo(right.CreatedAt);
        return timeCompare != 0 ? timeCompare : left.Id.CompareTo(right.Id);
    }
}
