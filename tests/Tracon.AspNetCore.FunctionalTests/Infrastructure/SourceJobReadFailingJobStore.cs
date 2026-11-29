namespace Tracon.AspNetCore.FunctionalTests.Infrastructure;

/// <summary>
/// A job store whose read of one job fails once it is armed and passes every other call to <paramref name="inner"/>. It
/// reproduces a store that cannot answer the question a resume or an answer asks before anything is written: which lane the
/// job of the run being continued is in.
/// </summary>
/// <param name="inner">The store every other call goes to.</param>
internal sealed class SourceJobReadFailingJobStore(IJobStore inner) : IJobStore
{
    private Guid _failingJobId;

    /// <summary>Makes the read of <paramref name="jobId"/> throw from now on.</summary>
    /// <param name="jobId">The job whose read fails.</param>
    public void FailReadOf(Guid jobId) => _failingJobId = jobId;

    public ValueTask<JobRecord?> GetAsync(string tenantId, Guid jobId, CancellationToken cancellationToken = default)
        => jobId == _failingJobId
            ? throw new InvalidOperationException("the job store cannot be read")
            : inner.GetAsync(tenantId, jobId, cancellationToken);

    public ValueTask<JobRecord> EnqueueAsync(JobRecord job, IReadOnlyList<string> items, CancellationToken cancellationToken = default)
        => inner.EnqueueAsync(job, items, cancellationToken);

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

    public ValueTask<IReadOnlyList<JobRecord>> QueryAsync(JobQuery query, CancellationToken cancellationToken = default)
        => inner.QueryAsync(query, cancellationToken);

    public ValueTask<IReadOnlyList<JobItemRecord>> ListItemsAsync(Guid jobId, CancellationToken cancellationToken = default)
        => inner.ListItemsAsync(jobId, cancellationToken);

    public ValueTask ReportItemAsync(JobItemResult item, CancellationToken cancellationToken = default)
        => inner.ReportItemAsync(item, cancellationToken);

    public ValueTask<IReadOnlyList<JobQueueDepth>> GetQueueDepthAsync(CancellationToken cancellationToken = default)
        => inner.GetQueueDepthAsync(cancellationToken);
}
