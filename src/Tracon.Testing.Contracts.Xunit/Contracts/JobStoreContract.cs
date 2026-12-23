using Tracon.Testing.Contracts.Internal;

namespace Tracon.Testing.Contracts.Storage;

/// <summary>
/// Behavior tests for the <see cref="IJobStore"/> contract.
/// </summary>
/// <remarks>
/// The in-memory store and the SQL stores must pass the same
/// scenarios. The lease-expiry test runs against real time (a short lease, then
/// the store asked again until the lease is over): the contract gets its store from
/// <c>CreateStoreAsync</c> and has no way to hand it a clock, so fake time is not used here. Only the
/// in-memory and SQLite stores take their clock through a <see cref="TimeProvider"/>;
/// PostgreSQL and SQL Server read the database server's own clock inside the lease
/// statements and ignore one. A test that needs two nodes with two clocks builds the
/// stores itself.
/// </remarks>
public abstract partial class JobStoreContract : TenantIsolationContract<IJobStore>
{
    /// <summary>How many times a pair of writers is released at one job: one race is a chance, forty are a measurement.</summary>
    private const int ConcurrentRounds = 150;

    /// <inheritdoc />
    protected override async ValueTask<object> SeedAsync(string tenantId, string name, CancellationToken cancellationToken)
        => (await Store.EnqueueAsync(TestData.Job(tenantId), [name], cancellationToken)).Id;

    /// <inheritdoc />
    protected override async ValueTask<bool> ExistsAsync(string tenantId, object key)
        => await Store.GetAsync(tenantId, (Guid)key) is not null;

    /// <inheritdoc />
    protected override async ValueTask<int> CountAsync(string tenantId, CancellationToken cancellationToken)
        => (await Store.QueryAsync(new JobQuery { TenantId = tenantId }, cancellationToken)).Count;

    /// <inheritdoc />
    /// <remarks>
    /// There is no delete in the job queue; the only destructive operation
    /// available to a tenant is cancel.
    /// </remarks>
    protected override async ValueTask<bool?> TryDeleteAsync(string tenantId, object key)
        => await Store.CancelAsync(tenantId, (Guid)key);

    [Fact]
    public async Task Enqueued_job_starts_pending_and_creates_items()
    {
        var job = await Store.EnqueueAsync(TestData.Job(), ["a", "b", "c"]);

        job.Status.ShouldBe(JobStatus.Pending);
        job.TotalItems.ShouldBe(3);
        job.Attempt.ShouldBe(0);

        var items = await Store.ListItemsAsync(job.Id);
        items.Count.ShouldBe(3);
        items.Select(static i => i.Seq).ShouldBe([0, 1, 2]);
        items.Select(static i => i.Input).ShouldBe(["a", "b", "c"]);
        items.ShouldAllBe(static i => i.Status == JobItemStatus.Pending);
    }

    [Fact]
    public async Task The_enqueued_job_is_the_job_a_read_reports()
    {
        // The text, the time and the payload the row holds, not those of the call: a SQL store writes U+0000 as
        // U+FFFD, PostgreSQL keeps microseconds and a JSON column does not keep the caller's spacing.
        var queued = TestData.Job() with
        {
            TargetName = "agent\0name",
            Payload = TestData.State("""{ "input" : [ "a", "b" ] }"""),
            ScheduledFor = new DateTimeOffset(2026, 11, 4, 9, 30, 15, TimeSpan.Zero).AddTicks(7),
            CreatedAt = new DateTimeOffset(2026, 11, 4, 9, 30, 14, TimeSpan.Zero).AddTicks(3),
            MaxAttempts = 3,

            // The column keeps whole milliseconds, so the sub-millisecond part is what the call and the row disagree on.
            MaxDuration = TimeSpan.FromTicks(15_000_007),
        };

        var job = await Store.EnqueueAsync(queued, ["a"]);
        var read = (await Store.GetAsync(job.TenantId, job.Id)).ShouldNotBeNull();

        job.TargetName.ShouldBe(read.TargetName);
        job.ScheduledFor.ShouldBe(read.ScheduledFor);
        job.CreatedAt.ShouldBe(read.CreatedAt);
        job.Payload.GetRawText().ShouldBe(read.Payload.GetRawText());
        job.Lane.ShouldBe(read.Lane);
        job.Status.ShouldBe(read.Status);
        job.TotalItems.ShouldBe(read.TotalItems);
        job.MaxAttempts.ShouldBe(read.MaxAttempts);
        job.MaxDuration.ShouldBe(read.MaxDuration);
    }

    [Fact]
    public async Task An_id_that_is_already_queued_is_refused_and_the_queued_job_is_kept()
    {
        // A caller that writes a job a crash left missing can race another caller writing the
        // same job (same id). The store's refusal of the second write is what keeps the work
        // from running twice: a store that replaced the job would reset a leased job to
        // Pending, and a second worker would lease it.
        var job = await Store.EnqueueAsync(TestData.Job(), ["a"]);
        var owner = Owner();

        (await LeaseAsync(owner, TimeSpan.FromMinutes(5))).ShouldNotBeNull();

        await Should.ThrowAsync<Exception>(async () => await Store.EnqueueAsync(job with { TargetName = "second-writer" }, ["b"]));

        var kept = (await Store.GetAsync(job.TenantId, job.Id)).ShouldNotBeNull();

        kept.Status.ShouldBe(JobStatus.Leased);
        kept.LeaseOwner.ShouldBe(owner);
        kept.TargetName.ShouldBe(job.TargetName);
        (await Store.ListItemsAsync(job.Id)).ShouldHaveSingleItem().Input.ShouldBe("a");
    }

    [Fact]
    public async Task Job_not_yet_due_cannot_be_leased()
    {
        await Store.EnqueueAsync(TestData.Job(scheduledFor: DateTimeOffset.UtcNow.AddMinutes(5)), ["a"]);

        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5))).ShouldBeNull();
    }

    [Fact]
    public async Task Leasing_marks_Leased_and_increments_the_attempt()
    {
        var job = await Store.EnqueueAsync(TestData.Job(), ["a"]);
        var owner = Owner();

        var leased = await LeaseAsync(owner, TimeSpan.FromMinutes(5));

        leased.ShouldNotBeNull();
        leased.Id.ShouldBe(job.Id);
        leased.Status.ShouldBe(JobStatus.Leased);
        leased.LeaseOwner.ShouldBe(owner);
        leased.Attempt.ShouldBe(1);

        // Stored by the lease itself, before the worker has run anything: a later reader learns that the job was taken.
        var stored = (await Store.GetAsync(job.TenantId, job.Id)).ShouldNotBeNull();

        stored.Attempt.ShouldBe(1);
        stored.StartedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_jobs_own_time_limit_survives_the_round_trip_and_the_lease()
    {
        // The worker reads the limit from the LEASED record,
        // so the lease query has to return it as well as the read: a store that drops it
        // there runs every job without its limit, silently.
        var job = await Store.EnqueueAsync(TestData.Job() with { MaxDuration = TimeSpan.FromMinutes(90) }, ["a"]);

        job.MaxDuration.ShouldBe(TimeSpan.FromMinutes(90));
        (await Store.GetAsync("default", job.Id))!.MaxDuration.ShouldBe(TimeSpan.FromMinutes(90));
        (await Store.QueryAsync(new JobQuery { TenantId = "default" })).Single().MaxDuration.ShouldBe(TimeSpan.FromMinutes(90));

        var leased = await LeaseAsync(Owner(), TimeSpan.FromMinutes(5));

        leased.ShouldNotBeNull();
        leased.MaxDuration.ShouldBe(TimeSpan.FromMinutes(90));
    }

    [Fact]
    public async Task A_jobs_time_limit_beyond_an_int_of_milliseconds_survives_the_round_trip_and_the_lease()
    {
        // Added. A store that keeps the limit in a 32-bit millisecond column
        // overflows at about 24.8 days and either throws or stores a wrong limit; the
        // 90 minutes above cannot tell it from a correct store. The dispatcher accepts a
        // limit up to the timer ceiling (about 49.7 days), so 30 days is a legal value.
        var limit = TimeSpan.FromDays(30);
        var job = await Store.EnqueueAsync(TestData.Job() with { MaxDuration = limit }, ["a"]);

        job.MaxDuration.ShouldBe(limit);
        (await Store.GetAsync("default", job.Id))!.MaxDuration.ShouldBe(limit);

        var leased = await LeaseAsync(Owner(), TimeSpan.FromMinutes(5));

        leased.ShouldNotBeNull();
        leased.MaxDuration.ShouldBe(limit);
    }

    [Fact]
    public async Task A_job_without_a_time_limit_reads_back_none()
    {
        var job = await Store.EnqueueAsync(TestData.Job(), ["a"]);

        (await Store.GetAsync("default", job.Id))!.MaxDuration.ShouldBeNull();
        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5)))!.MaxDuration.ShouldBeNull();
    }

    [Fact]
    public async Task Leased_job_is_not_given_to_another_worker_before_expiry()
    {
        await Store.EnqueueAsync(TestData.Job(), ["a"]);
        await LeaseAsync(Owner(), TimeSpan.FromMinutes(5));

        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5))).ShouldBeNull();
    }

    [Fact]
    public async Task Job_can_be_re_leased_once_the_lease_expires()
    {
        var job = await Store.EnqueueAsync(TestData.Job(), ["a"]);

        await LeaseAsync(Owner(), TimeSpan.FromMilliseconds(20));

        var reclaimed = await LeaseOnceExpiredAsync(Owner(), TimeSpan.FromMinutes(5));

        reclaimed.Id.ShouldBe(job.Id);
        reclaimed.Attempt.ShouldBe(2);
    }

    [Fact]
    public async Task MarkRunningAsync_works_only_for_the_real_owner()
    {
        var job = await Store.EnqueueAsync(TestData.Job(), ["a"]);
        var lease = await LeaseOfAsync(Owner(), TimeSpan.FromMinutes(5));

        (await Store.MarkRunningAsync(lease with { Owner = Owner() })).ShouldBeFalse();
        (await Store.MarkRunningAsync(lease)).ShouldBeTrue();

        var current = await Store.GetAsync(job.TenantId, job.Id);
        current!.Status.ShouldBe(JobStatus.Running);
    }

    [Fact]
    public async Task ReportItemAsync_is_idempotent()
    {
        var job = await Store.EnqueueAsync(TestData.Job(), ["a", "b"]);
        var result = new JobItemResult { JobId = job.Id, Seq = 0, Status = JobItemStatus.Completed, RunId = Guid.NewGuid() };

        await Store.ReportItemAsync(result);
        await Store.ReportItemAsync(result);

        var current = await Store.GetAsync(job.TenantId, job.Id);
        current!.DoneItems.ShouldBe(1);
        current.FailedItems.ShouldBe(0);
    }

    /// <summary>
    /// A pending report marks the item with the run that is processing it and
    /// counts nothing; the report that finishes the item is counted once.
    /// </summary>
    /// <remarks>
    /// Workflow recovery writes the run id on the item BEFORE the run starts, so a
    /// job leased again after a crash finds the run the item was processing. A
    /// store that counted the marker, or finished the item on it, would close the
    /// job as done while its work was still in flight.
    /// </remarks>
    [Fact]
    public async Task A_pending_report_marks_the_item_and_counts_nothing()
    {
        var job = await Store.EnqueueAsync(TestData.Job(), ["a"]);
        var markedRun = Guid.NewGuid();
        var finishingRun = Guid.NewGuid();

        await Store.ReportItemAsync(new JobItemResult { JobId = job.Id, Seq = 0, Status = JobItemStatus.Pending, RunId = markedRun });

        var marked = (await Store.ListItemsAsync(job.Id)).ShouldHaveSingleItem();
        marked.Status.ShouldBe(JobItemStatus.Pending);
        marked.RunId.ShouldBe(markedRun);

        var unchanged = await Store.GetAsync(job.TenantId, job.Id);
        unchanged!.DoneItems.ShouldBe(0);
        unchanged.FailedItems.ShouldBe(0);

        await Store.ReportItemAsync(new JobItemResult { JobId = job.Id, Seq = 0, Status = JobItemStatus.Completed, RunId = finishingRun });

        var finished = (await Store.ListItemsAsync(job.Id)).ShouldHaveSingleItem();
        finished.Status.ShouldBe(JobItemStatus.Completed);
        finished.RunId.ShouldBe(finishingRun);

        var counted = await Store.GetAsync(job.TenantId, job.Id);
        counted!.DoneItems.ShouldBe(1);
        counted.FailedItems.ShouldBe(0);
    }

    /// <summary>
    /// A report for an item that already finished changes neither the item nor
    /// the counters.
    /// </summary>
    /// <remarks>
    /// The SQL stores update an item only while it is pending. A store that
    /// overwrote a finished item let a late report from a worker whose lease had
    /// expired rewrite the result the job already gave, and a marker written
    /// after the item finished would turn it back into a pending item.
    /// </remarks>
    [Fact]
    public async Task A_report_for_a_finished_item_changes_nothing()
    {
        var job = await Store.EnqueueAsync(TestData.Job(), ["a"]);
        var finishingRun = Guid.NewGuid();

        await Store.ReportItemAsync(new JobItemResult { JobId = job.Id, Seq = 0, Status = JobItemStatus.Completed, RunId = finishingRun });
        await Store.ReportItemAsync(new JobItemResult { JobId = job.Id, Seq = 0, Status = JobItemStatus.Failed, RunId = Guid.NewGuid(), Error = "late" });
        await Store.ReportItemAsync(new JobItemResult { JobId = job.Id, Seq = 0, Status = JobItemStatus.Pending, RunId = Guid.NewGuid() });

        var item = (await Store.ListItemsAsync(job.Id)).ShouldHaveSingleItem();
        item.Status.ShouldBe(JobItemStatus.Completed);
        item.RunId.ShouldBe(finishingRun);
        item.Error.ShouldBeNull();

        var current = await Store.GetAsync(job.TenantId, job.Id);
        current!.DoneItems.ShouldBe(1);
        current.FailedItems.ShouldBe(0);
    }

    [Fact]
    public async Task ReportItemAsync_counts_successful_and_failed_items_separately()
    {
        var job = await Store.EnqueueAsync(TestData.Job(), ["a", "b"]);

        await Store.ReportItemAsync(new JobItemResult { JobId = job.Id, Seq = 0, Status = JobItemStatus.Completed });
        await Store.ReportItemAsync(new JobItemResult { JobId = job.Id, Seq = 1, Status = JobItemStatus.Failed, Error = "blew up" });

        var current = await Store.GetAsync(job.TenantId, job.Id);
        current!.DoneItems.ShouldBe(1);
        current.FailedItems.ShouldBe(1);

        var items = await Store.ListItemsAsync(job.Id);
        items.Single(static i => i.Seq == 1).Error.ShouldBe("blew up");
        items.Single(static i => i.Seq == 1).Status.ShouldBe(JobItemStatus.Failed);
    }

    [Fact]
    public async Task CompleteAsync_releases_the_lease()
    {
        var job = await Store.EnqueueAsync(TestData.Job(), ["a"]);
        var lease = await LeaseOfAsync(Owner(), TimeSpan.FromMinutes(5));

        (await Store.CompleteAsync(
            lease,
            new JobCompletion
            {
                Status = JobStatus.Completed,
                CompletedAt = DateTimeOffset.UtcNow,
            })).ShouldBeTrue();

        var current = await Store.GetAsync(job.TenantId, job.Id);
        current!.Status.ShouldBe(JobStatus.Completed);
        current.LeaseOwner.ShouldBeNull();
        current.LeaseUntil.ShouldBeNull();
        current.CompletedAt.ShouldNotBeNull();
    }

    [Theory]
    [InlineData(JobStatus.Cancelled)]
    [InlineData(JobStatus.Completed)]
    [InlineData(JobStatus.Failed)]
    public async Task A_job_that_ended_is_never_leased_again(JobStatus ending)
    {
        var job = await Store.EnqueueAsync(TestData.Job(), ["a"]);

        if (ending == JobStatus.Cancelled)
        {
            (await Store.CancelAsync(job.TenantId, job.Id)).ShouldBeTrue();
        }
        else
        {
            var lease = await LeaseOfAsync(Owner(), TimeSpan.FromMinutes(5));
            (await Store.CompleteAsync(lease, new JobCompletion { Status = ending, CompletedAt = DateTimeOffset.UtcNow }))
                .ShouldBeTrue();
        }

        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5))).ShouldBeNull();
        (await Store.GetAsync(job.TenantId, job.Id)).ShouldNotBeNull().Status.ShouldBe(ending);
    }

    [Fact]
    public async Task ReleaseForRetryAsync_returns_to_pending_without_resetting_the_attempt()
    {
        var job = await Store.EnqueueAsync(TestData.Job(), ["a"]);
        var lease = await LeaseOfAsync(Owner(), TimeSpan.FromMinutes(5));

        (await Store.ReleaseForRetryAsync(lease, "temporary error")).ShouldBeTrue();

        var current = await Store.GetAsync(job.TenantId, job.Id);
        current!.Status.ShouldBe(JobStatus.Pending);
        current.Attempt.ShouldBe(1);
        current.ErrorMessage.ShouldBe("temporary error");

        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5))).ShouldNotBeNull();
    }

    private static long Count(IReadOnlyList<JobQueueDepth> depth, string lane, JobStatus status)
        => depth
            .Where(row => string.Equals(row.Lane, lane, StringComparison.Ordinal) && row.Status == status)
            .Sum(static row => row.Count);

    private async Task<JobLease> LeaseOfAsync(string owner, TimeSpan leaseDuration)
        => JobLease.Of((await LeaseAsync(owner, leaseDuration)).ShouldNotBeNull());

    private ValueTask<JobRecord?> LeaseAsync(
        string owner,
        TimeSpan leaseDuration,
        IReadOnlyList<string>? lanes = null,
        JobTenantCap? tenantCap = null,
        IReadOnlyList<JobTenantCap>? tenantCaps = null)
        => Store.LeaseAsync(new JobLeaseRequest
        {
            Owner = owner,
            LeaseDuration = leaseDuration,
            Lanes = lanes,
            TenantCaps = tenantCaps ?? (tenantCap is null ? null : [tenantCap]),
        });

    /// <summary>
    /// Leases a job as soon as the store lets it, which for a job that is held is when the lease on it has run out on the
    /// store's own clock.
    /// </summary>
    private async Task<JobRecord> LeaseOnceExpiredAsync(string owner, TimeSpan leaseDuration, JobTenantCap? tenantCap = null)
        => (await UntilAnswered.AskAsync(
            () => LeaseAsync(owner, leaseDuration, tenantCap: tenantCap),
            static leased => leased is not null,
            "the lease that holds the job to run out on the store's clock"))!;

    private async Task LeaseOnceExpiredWithCapsAsync(string owner, TimeSpan leaseDuration, IReadOnlyList<JobTenantCap> caps)
        => _ = (await UntilAnswered.AskAsync(
            () => LeaseAsync(owner, leaseDuration, tenantCaps: caps),
            static leased => leased is not null,
            "the lease that holds the job to run out on the store's clock"))!;

    private static JobTenantCap WorkflowCap(int max)
        => new() { HandlerKeys = [JobHandlerKeys.Workflow, JobHandlerKeys.WorkflowRun], MaxLeasedPerTenant = max };

    private static JobTenantCap MediaCap(int max)
        => new() { HandlerKeys = [JobHandlerKeys.AgentBatch, JobHandlerKeys.AgentRun], MaxLeasedPerTenant = max };

    private static JobTenantCap ReportCap(int max)
        => new() { HandlerKeys = [JobHandlerKeys.Eval], MaxLeasedPerTenant = max };

    /// <summary>A workflow job that is already due, <paramref name="age"/> old: a larger age is older and is leased first.</summary>
    private static JobRecord WorkflowJob(string tenantId, int age, string handlerKey = JobHandlerKeys.Workflow)
        => TestData.Job(tenantId, DateTimeOffset.UtcNow - TimeSpan.FromMinutes(age)) with { HandlerKey = handlerKey };

    private static string Owner() => $"worker-{Guid.NewGuid():N}";
}
