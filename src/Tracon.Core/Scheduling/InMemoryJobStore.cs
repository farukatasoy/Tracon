using System.Collections.Concurrent;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>
/// A store that keeps queued jobs and their items in process memory.
/// </summary>
/// <remarks>
/// <para>
/// Leasing is protected by locking the <c>_jobs</c> dictionary itself, so no separate
/// lock field is needed (an <c>object</c> one would trigger MA0158). Two competing <see cref="LeaseAsync"/> calls cannot
/// return the same job. This matches the contract from <c>FOR UPDATE SKIP LOCKED</c> in PostgreSQL.
/// </para>
/// <para>
/// <strong>Limits:</strong> process lifetime and a single node. Use
/// <c>Tracon.PostgreSql</c> in production.
/// </para>
/// </remarks>
internal sealed class InMemoryJobStore : IJobStore
{
    private readonly ConcurrentDictionary<Guid, JobRecord> _jobs = new();
    private readonly ConcurrentDictionary<Guid, List<JobItemRecord>> _items = new();
    private readonly TimeProvider _clock;

    // The end of a lease is a span of time, so it is written and compared on a reading a step of the wall clock does not move.
    // A promise made on the calendar (scheduled_for, the end of a retry delay) stays on the wall clock.
    private readonly SteadyClock _leaseClock;
    private readonly IOptionsMonitor<TraconSchedulingOptions>? _schedulingOptions;

    /// <summary>Initializes a new in-memory job store.</summary>
    /// <param name="timeProvider">The time provider. Uses <see cref="TimeProvider.System"/> when omitted.</param>
    /// <param name="schedulingOptions">
    /// The source for <c>LaneByHandlerKey</c>. <see langword="null"/> disables lane-by-key resolution.
    /// </param>
    public InMemoryJobStore(TimeProvider? timeProvider = null, IOptionsMonitor<TraconSchedulingOptions>? schedulingOptions = null)
    {
        _clock = timeProvider ?? TimeProvider.System;
        _leaseClock = SteadyClock.For(_clock);
        _schedulingOptions = schedulingOptions;
    }

    /// <inheritdoc />
    public ValueTask<JobRecord> EnqueueAsync(
        JobRecord job,
        IReadOnlyList<string> items,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(items);
        cancellationToken.ThrowIfCancellationRequested();

        var lane = JobLanes.Resolve(job.Lane, job.HandlerKey, _schedulingOptions?.CurrentValue.LaneByHandlerKey);

        var record = job with
        {
            TenantId = AmbientTenantScope.Normalize(job.TenantId),
            Lane = lane,
            Status = JobStatus.Pending,
            TotalItems = items.Count,
            DoneItems = 0,
            FailedItems = 0,
            Attempt = 0,
            LeaseOwner = null,
            LeaseUntil = null,
            StartedAt = null,
            CompletedAt = null,
            ErrorMessage = null,
        };

        var itemRecords = new List<JobItemRecord>(items.Count);

        for (var seq = 0; seq < items.Count; seq++)
        {
            itemRecords.Add(new JobItemRecord
            {
                Id = Guid.NewGuid(),
                JobId = record.Id,
                Seq = seq,
                Input = items[seq],
                Status = JobItemStatus.Pending,
            });
        }

        // A second job with a stored id is refused, as the SQL stores' primary key refuses it.
        // Replacing it would reset a leased job to Pending and let a second worker lease it; the
        // caller that writes a job a crash left missing relies on the refusal (QueuedRunPlaceholder).
        //
        // The job and its items appear together: a worker that leases between the two writes would hold a job with no
        // items, and finish it as an empty one. The lease takes the same lock.
        lock (_jobs)
        {
            if (!_jobs.TryAdd(record.Id, record))
            {
                throw new InvalidOperationException($"A job with id '{record.Id}' is already queued.");
            }

            _items[record.Id] = itemRecords;
        }

        return new ValueTask<JobRecord>(record);
    }

    /// <inheritdoc />
    public ValueTask<JobRecord?> LeaseAsync(
        JobLeaseRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Owner, nameof(request));
        LeaseTimeRange.ThrowIfInvalid(request.LeaseDuration, LeaseTimeRange.LeaseRequestDurationName);

        var owner = request.Owner;
        cancellationToken.ThrowIfCancellationRequested();

        var lanes = request.Lanes;
        var ceilings = JobTenantCapRules.Flatten(request.TenantCaps, nameof(request));
        var capOfKey = ceilings.Count == 0 ? null : ceilings.ToDictionary(static row => row.HandlerKey, StringComparer.Ordinal);

        var now = _clock.GetUtcNow();
        var leaseNow = _leaseClock.Now;

        lock (_jobs)
        {
            // The tenants at a ceiling, counted once per call: a lease that is still alive counts, an
            // expired one does not (the same rule as the SQL stores' lease_until >= now). Each ceiling is
            // counted by itself; a tenant is skipped only for the keys of the ceiling it has reached.
            var tenantsAtCap = capOfKey is null ? null : TenantsAtCap(capOfKey, leaseNow);

            JobRecord? candidate = null;

            foreach (var job in _jobs.Values)
            {
                if (lanes is { Count: > 0 } && !lanes.Contains(job.Lane, StringComparer.Ordinal))
                {
                    continue;
                }

                // The same rule as the SQL stores: a pending job is ready when the wall clock reaches the time it is
                // scheduled for; a job whose lease is over is ready again whatever time it was scheduled for, since it was
                // ready when it was leased (and a wall clock stepped back must not keep it waiting).
                var claimable = (job.Status == JobStatus.Pending && job.ScheduledFor <= now)
                    || (job.Status is JobStatus.Leased or JobStatus.Running
                        && job.LeaseUntil is { } leaseUntil
                        && leaseUntil < leaseNow);

                if (!claimable)
                {
                    continue;
                }

                if (capOfKey is not null
                    && capOfKey.TryGetValue(job.HandlerKey, out var jobCeiling)
                    && tenantsAtCap!.Contains((job.TenantId, jobCeiling.Group)))
                {
                    continue;
                }

                if (candidate is null || job.ScheduledFor < candidate.ScheduledFor)
                {
                    candidate = job;
                }
            }

            if (candidate is null)
            {
                return new ValueTask<JobRecord?>(result: null);
            }

            var leased = candidate with
            {
                Status = JobStatus.Leased,
                LeaseOwner = owner,
                LeaseUntil = leaseNow + request.LeaseDuration,
                Attempt = candidate.Attempt + 1,
                StartedAt = candidate.StartedAt ?? now,
            };

            _jobs[leased.Id] = leased;

            return new ValueTask<JobRecord?>(leased);
        }
    }

    private HashSet<(string TenantId, int Group)> TenantsAtCap(
        Dictionary<string, JobTenantCapRules.KeyCeiling> capOfKey,
        DateTimeOffset leaseNow)
    {
        // A job's tenant is stored in its canonical form (EnqueueAsync folds it), so an ordinal comparison already
        // counts "Acme" and "acme" as one tenant, as the SQL stores do.
        var counts = new Dictionary<(string TenantId, int Group), int>();
        var atCap = new HashSet<(string TenantId, int Group)>();

        foreach (var job in _jobs.Values)
        {
            if (job.Status is JobStatus.Leased or JobStatus.Running
                && job.LeaseUntil is { } leaseUntil
                && leaseUntil >= leaseNow
                && capOfKey.TryGetValue(job.HandlerKey, out var ceiling))
            {
                var held = (job.TenantId, ceiling.Group);
                var count = counts.GetValueOrDefault(held) + 1;
                counts[held] = count;

                if (count >= ceiling.Max)
                {
                    atCap.Add(held);
                }
            }
        }

        return atCap;
    }

    /// <inheritdoc />
    public ValueTask<bool> RenewLeaseAsync(
        JobLease lease,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        LeaseTimeRange.ThrowIfInvalid(leaseDuration, nameof(leaseDuration));
        cancellationToken.ThrowIfCancellationRequested();

        lock (_jobs)
        {
            if (_jobs.TryGetValue(lease.JobId, out var job) && Holds(job, lease))
            {
                _jobs[lease.JobId] = job with { LeaseUntil = _leaseClock.Now + leaseDuration };

                return new ValueTask<bool>(true);
            }

            return new ValueTask<bool>(false);
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> MarkRunningAsync(JobLease lease, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_jobs)
        {
            if (_jobs.TryGetValue(lease.JobId, out var job) && job.Status == JobStatus.Leased && Holds(job, lease))
            {
                _jobs[lease.JobId] = job with { Status = JobStatus.Running };
                return new ValueTask<bool>(true);
            }

            return new ValueTask<bool>(false);
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> CompleteAsync(JobLease lease, JobCompletion completion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(completion);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_jobs)
        {
            // A terminal job is never changed, and neither is a job whose lease went to
            // another attempt — the same rules the SQL stores apply in the one statement.
            if (_jobs.TryGetValue(lease.JobId, out var job) && Holds(job, lease))
            {
                _jobs[lease.JobId] = job with
                {
                    Status = completion.Status,
                    CompletedAt = completion.CompletedAt,
                    ErrorMessage = completion.ErrorMessage,
                    LeaseOwner = null,
                    LeaseUntil = null,
                };

                return new ValueTask<bool>(true);
            }

            return new ValueTask<bool>(false);
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> ReleaseForRetryAsync(
        JobLease lease,
        string errorMessage,
        TimeSpan? retryAfter = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        LeaseTimeRange.ThrowIfInvalidRetryDelay(retryAfter, nameof(retryAfter));
        cancellationToken.ThrowIfCancellationRequested();

        lock (_jobs)
        {
            if (_jobs.TryGetValue(lease.JobId, out var job) && Holds(job, lease))
            {
                // Backoff is represented through ScheduledFor, which leasing already
                // filters. There is no separate "next attempt" field.
                var scheduledFor = retryAfter is { } delay && delay > TimeSpan.Zero
                    ? _clock.GetUtcNow() + delay
                    : job.ScheduledFor;

                _jobs[lease.JobId] = job with
                {
                    Status = JobStatus.Pending,
                    LeaseOwner = null,
                    LeaseUntil = null,
                    ErrorMessage = errorMessage,
                    ScheduledFor = scheduledFor,
                };

                return new ValueTask<bool>(true);
            }

            return new ValueTask<bool>(false);
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> ReleaseInterruptedAsync(JobLease lease, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_jobs)
        {
            if (_jobs.TryGetValue(lease.JobId, out var job) && Holds(job, lease))
            {
                // The attempt the lease counted is given back, and nothing else moves: the job keeps its place in the
                // queue (ScheduledFor) and its last error.
                _jobs[lease.JobId] = job with
                {
                    Status = JobStatus.Pending,
                    LeaseOwner = null,
                    LeaseUntil = null,
                    Attempt = Math.Max(job.Attempt - 1, 0),
                };

                return new ValueTask<bool>(true);
            }

            return new ValueTask<bool>(false);
        }
    }

    /// <summary>
    /// Whether <paramref name="lease"/> is the job's current lease: the same owner and attempt, on a job
    /// that is still open. The SQL stores state the same three conditions in their WHERE clause.
    /// </summary>
    private static bool Holds(JobRecord job, JobLease lease)
        => job.Status is JobStatus.Leased or JobStatus.Running
           && job.Attempt == lease.Attempt
           && string.Equals(job.LeaseOwner, lease.Owner, StringComparison.Ordinal);

    /// <inheritdoc />
    public ValueTask<bool> CancelAsync(string tenantId, Guid jobId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        cancellationToken.ThrowIfCancellationRequested();

        tenantId = AmbientTenantScope.Normalize(tenantId);

        lock (_jobs)
        {
            if (!_jobs.TryGetValue(jobId, out var job)
                || !string.Equals(job.TenantId, tenantId, StringComparison.Ordinal))
            {
                return new ValueTask<bool>(false);
            }

            if (job.Status is not (JobStatus.Pending or JobStatus.Leased or JobStatus.Running))
            {
                return new ValueTask<bool>(false);
            }

            _jobs[jobId] = job with
            {
                Status = JobStatus.Cancelled,
                CompletedAt = _clock.GetUtcNow(),
                LeaseOwner = null,
                LeaseUntil = null,
            };

            return new ValueTask<bool>(true);
        }
    }

    /// <inheritdoc />
    public ValueTask<JobRecord?> GetAsync(string tenantId, Guid jobId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        cancellationToken.ThrowIfCancellationRequested();

        tenantId = AmbientTenantScope.Normalize(tenantId);

        if (_jobs.TryGetValue(jobId, out var job) && string.Equals(job.TenantId, tenantId, StringComparison.Ordinal))
        {
            return new ValueTask<JobRecord?>(job);
        }

        return new ValueTask<JobRecord?>(result: null);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<JobRecord>> QueryAsync(JobQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();

        var matches = new List<JobRecord>();
        var queryTenantId = AmbientTenantScope.NormalizeOrNull(query.TenantId);

        foreach (var job in _jobs.Values)
        {
            if (queryTenantId is not null && !string.Equals(job.TenantId, queryTenantId, StringComparison.Ordinal))
            {
                continue;
            }

            if (query.HandlerKey is { } handlerKey && !string.Equals(job.HandlerKey, handlerKey, StringComparison.Ordinal))
            {
                continue;
            }

            if (query.Lane is { } lane && !string.Equals(job.Lane, lane, StringComparison.Ordinal))
            {
                continue;
            }

            if (query.Status is { } status && job.Status != status)
            {
                continue;
            }

            if (query.ScheduleId is { } scheduleId && job.ScheduleId != scheduleId)
            {
                continue;
            }

            matches.Add(job);
        }

        matches.Sort(static (left, right) => right.CreatedAt.CompareTo(left.CreatedAt));

        var start = Math.Clamp(query.Skip, 0, matches.Count);
        var count = Math.Clamp(query.Take, 0, matches.Count - start);

        return new ValueTask<IReadOnlyList<JobRecord>>(matches.GetRange(start, count));
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<JobItemRecord>> ListItemsAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!_items.TryGetValue(jobId, out var log))
        {
            return new ValueTask<IReadOnlyList<JobItemRecord>>([]);
        }

        JobItemRecord[] snapshot;

        lock (log)
        {
            snapshot = [.. log];
        }

        Array.Sort(snapshot, static (left, right) => left.Seq.CompareTo(right.Seq));

        return new ValueTask<IReadOnlyList<JobItemRecord>>(snapshot);
    }

    /// <inheritdoc />
    public ValueTask ReportItemAsync(JobItemResult item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        cancellationToken.ThrowIfCancellationRequested();

        if (!_items.TryGetValue(item.JobId, out var log))
        {
            return default;
        }

        lock (log)
        {
            var index = log.FindIndex(candidate => candidate.Seq == item.Seq);

            if (index < 0)
            {
                return default;
            }

            // 🚨 Only a pending item changes, the same guard the SQL stores
            // apply (`WHERE status = 0`). Overwriting a finished item let a late
            // report from a worker whose lease had expired rewrite the result the
            // job already gave, and a recovery marker (a Pending report) turned a
            // finished item back into a pending one.
            if (log[index].Status != JobItemStatus.Pending)
            {
                return default;
            }

            log[index] = log[index] with
            {
                Status = item.Status,
                RunId = item.RunId,
                Error = item.Error,
            };

            // A Pending report is a marker: it records the run id and counts
            // nothing. The report that finishes the item is counted once.
            lock (_jobs)
            {
                if (_jobs.TryGetValue(item.JobId, out var job))
                {
                    _jobs[item.JobId] = job with
                    {
                        DoneItems = job.DoneItems + (item.Status == JobItemStatus.Completed ? 1 : 0),
                        FailedItems = job.FailedItems + (item.Status == JobItemStatus.Failed ? 1 : 0),
                    };
                }
            }
        }

        return default;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Deliberately tenant-agnostic, like <see cref="LeaseAsync"/>: queue depth
    /// is an operator signal about the worker pool, which leases across every
    /// tenant. (The <c>TenantAgnostic</c> marker itself lives in the SQL linked
    /// source and is not reachable from this assembly; the SQL implementation
    /// carries it.)
    /// </remarks>
    public ValueTask<IReadOnlyList<JobQueueDepth>> GetQueueDepthAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var counts = new Dictionary<(string Lane, JobStatus Status), long>();

        foreach (var job in _jobs.Values)
        {
            // Only the OPEN statuses. Terminal ones are counted by the
            // tracon.job.executions counter as each job finishes.
            if (job.Status is not (JobStatus.Pending or JobStatus.Leased or JobStatus.Running))
            {
                continue;
            }

            var key = (job.Lane, job.Status);
            counts[key] = counts.TryGetValue(key, out var current) ? current + 1 : 1;
        }

        var depths = new List<JobQueueDepth>(counts.Count);

        foreach (var ((lane, status), count) in counts)
        {
            depths.Add(new JobQueueDepth { Lane = lane, Status = status, Count = count });
        }

        return new ValueTask<IReadOnlyList<JobQueueDepth>>(depths);
    }
}
