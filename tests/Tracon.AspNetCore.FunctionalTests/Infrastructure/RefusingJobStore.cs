namespace Tracon.AspNetCore.FunctionalTests.Infrastructure;

/// <summary>
/// A queue whose enqueue fails for one handler key and passes every other call
/// to <paramref name="inner"/>. It reproduces a queue that refuses the job after
/// the endpoint has opened the run's placeholder row.
/// </summary>
/// <param name="inner">The store every other call goes to.</param>
/// <param name="refusedHandlerKey">The handler key whose enqueue throws.</param>
/// <param name="afterCommit">
/// When given, the refused enqueue writes the job first, awaits this and then throws: a write the queue committed and
/// reported as failed. A repeat of the same job is refused by <paramref name="inner"/> itself.
/// </param>
internal sealed class RefusingJobStore(IJobStore inner, string refusedHandlerKey, Func<Task>? afterCommit = null) : IJobStore
{
    public ValueTask<JobRecord> EnqueueAsync(JobRecord job, IReadOnlyList<string> items, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(job.HandlerKey, refusedHandlerKey, StringComparison.Ordinal))
        {
            return inner.EnqueueAsync(job, items, cancellationToken);
        }

        return afterCommit is null
            ? throw new InvalidOperationException("the queue is unavailable")
            : CommitThenFailAsync(job, items, cancellationToken);
    }

    private async ValueTask<JobRecord> CommitThenFailAsync(JobRecord job, IReadOnlyList<string> items, CancellationToken cancellationToken)
    {
        await inner.EnqueueAsync(job, items, cancellationToken);
        await afterCommit!();

        throw new InvalidOperationException("the queue committed the job and lost its answer");
    }

    public ValueTask<JobRecord?> LeaseAsync(JobLeaseRequest request, CancellationToken cancellationToken = default)
        => inner.LeaseAsync(request, cancellationToken);

    public ValueTask<bool> RenewLeaseAsync(JobLease lease, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
        => inner.RenewLeaseAsync(lease, leaseDuration, cancellationToken);

    public ValueTask<bool> MarkRunningAsync(JobLease lease, CancellationToken cancellationToken = default)
        => inner.MarkRunningAsync(lease, cancellationToken);

    public ValueTask<bool> CompleteAsync(JobLease lease, JobCompletion completion, CancellationToken cancellationToken = default)
        => inner.CompleteAsync(lease, completion, cancellationToken);

    public ValueTask<bool> ReleaseForRetryAsync(JobLease lease, string errorMessage, TimeSpan? retryAfter = null, CancellationToken cancellationToken = default)
        => inner.ReleaseForRetryAsync(lease, errorMessage, retryAfter, cancellationToken);

    public ValueTask<bool> ReleaseInterruptedAsync(JobLease lease, CancellationToken cancellationToken = default)
        => inner.ReleaseInterruptedAsync(lease, cancellationToken);

    public ValueTask<bool> CancelAsync(string tenantId, Guid jobId, CancellationToken cancellationToken = default)
        => inner.CancelAsync(tenantId, jobId, cancellationToken);

    public ValueTask<JobRecord?> GetAsync(string tenantId, Guid jobId, CancellationToken cancellationToken = default)
        => inner.GetAsync(tenantId, jobId, cancellationToken);

    public ValueTask<IReadOnlyList<JobRecord>> QueryAsync(JobQuery query, CancellationToken cancellationToken = default)
        => inner.QueryAsync(query, cancellationToken);

    public ValueTask<IReadOnlyList<JobItemRecord>> ListItemsAsync(Guid jobId, CancellationToken cancellationToken = default)
        => inner.ListItemsAsync(jobId, cancellationToken);

    public ValueTask ReportItemAsync(JobItemResult item, CancellationToken cancellationToken = default)
        => inner.ReportItemAsync(item, cancellationToken);

    public ValueTask<IReadOnlyList<JobQueueDepth>> GetQueueDepthAsync(CancellationToken cancellationToken = default)
        => inner.GetQueueDepthAsync(cancellationToken);
}
