namespace Tracon.Testing.Contracts.Storage;

// The scenarios for cancellation, tenant, handler-key and lane filters, and queue depth.
public abstract partial class JobStoreContract
{
    [Theory]
    [InlineData(JobStatus.Pending, true)]
    [InlineData(JobStatus.Completed, false)]
    [InlineData(JobStatus.Failed, false)]
    public async Task CancelAsync_works_only_in_eligible_states(JobStatus status, bool expected)
    {
        var job = await Store.EnqueueAsync(TestData.Job(), ["a"]);

        if (status is JobStatus.Completed or JobStatus.Failed)
        {
            var lease = await LeaseOfAsync(Owner(), TimeSpan.FromMinutes(5));

            (await Store.CompleteAsync(lease, new JobCompletion { Status = status, CompletedAt = DateTimeOffset.UtcNow })).ShouldBeTrue();
        }

        (await Store.CancelAsync(job.TenantId, job.Id)).ShouldBe(expected);
    }

    [Fact]
    public async Task CancelAsync_does_not_affect_another_tenants_job()
    {
        var job = await Store.EnqueueAsync(TestData.Job(tenantId: "tenant-a"), ["a"]);

        (await Store.CancelAsync("tenant-b", job.Id)).ShouldBeFalse();

        var current = await Store.GetAsync("tenant-a", job.Id);
        current!.Status.ShouldBe(JobStatus.Pending);
    }

    [Fact]
    public async Task GetAsync_returns_null_for_another_tenant()
    {
        var job = await Store.EnqueueAsync(TestData.Job(tenantId: "tenant-a"), ["a"]);

        (await Store.GetAsync("tenant-b", job.Id)).ShouldBeNull();
    }

    [Fact]
    public async Task QueryAsync_filters_by_tenant()
    {
        await Store.EnqueueAsync(TestData.Job(tenantId: "tenant-a"), ["a"]);
        await Store.EnqueueAsync(TestData.Job(tenantId: "tenant-b"), ["a"]);

        var results = await Store.QueryAsync(new JobQuery { TenantId = "tenant-a" });

        results.ShouldHaveSingleItem();
        results[0].TenantId.ShouldBe("tenant-a");
    }

    [Fact]
    public async Task QueryAsync_filters_by_handler_key()
    {
        await Store.EnqueueAsync(
            TestData.Job() with { HandlerKey = JobHandlerKeys.AgentBatch }, ["a"]);
        await Store.EnqueueAsync(
            TestData.Job() with { HandlerKey = JobHandlerKeys.Retention }, ["a"]);

        var results = await Store.QueryAsync(
            new JobQuery { HandlerKey = JobHandlerKeys.Retention });

        results.ShouldHaveSingleItem();
        results[0].HandlerKey.ShouldBe(JobHandlerKeys.Retention);
    }

    [Fact]
    public async Task QueryAsync_returns_nothing_for_a_handler_key_no_job_uses()
    {
        await Store.EnqueueAsync(TestData.Job() with { HandlerKey = JobHandlerKeys.AgentBatch }, ["a"]);

        (await Store.QueryAsync(new JobQuery { HandlerKey = "contoso.absent" })).ShouldBeEmpty();
    }

    [Fact]
    public async Task QueryAsync_treats_an_empty_handler_key_as_a_filter_that_matches_nothing()
    {
        // 🚨 An EXPLICIT empty string is a filter, not "no filter" — the two
        // implementations diverged here before. `null` means unfiltered; the
        // empty string is a value no valid key can equal, so it matches nothing.
        await Store.EnqueueAsync(TestData.Job() with { HandlerKey = JobHandlerKeys.AgentBatch }, ["a"]);

        (await Store.QueryAsync(new JobQuery { HandlerKey = "" })).ShouldBeEmpty();
        (await Store.QueryAsync(new JobQuery { HandlerKey = null })).ShouldNotBeEmpty();
    }

    [Fact]
    public async Task Enqueued_job_defaults_to_the_default_lane()
    {
        var job = await Store.EnqueueAsync(TestData.Job(), ["a"]);

        job.Lane.ShouldBe(JobLanes.Default);
    }

    [Fact]
    public async Task Lease_with_a_lane_filter_only_returns_a_job_in_that_lane()
    {
        await Store.EnqueueAsync(TestData.Job() with { Lane = "default" }, ["a"]);
        var mediaJob = await Store.EnqueueAsync(TestData.Job() with { Lane = "media" }, ["a"]);

        var leased = await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), ["media"]);

        leased.ShouldNotBeNull();
        leased.Id.ShouldBe(mediaJob.Id);
        leased.Lane.ShouldBe("media");
    }

    [Fact]
    public async Task Lease_with_a_lane_filter_never_returns_a_job_from_an_unlisted_lane()
    {
        await Store.EnqueueAsync(TestData.Job() with { Lane = "default" }, ["a"]);

        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), ["media"])).ShouldBeNull();
    }

    [Fact]
    public async Task Lease_with_null_lanes_applies_no_filter()
    {
        await Store.EnqueueAsync(TestData.Job() with { Lane = "media" }, ["a"]);

        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), lanes: null)).ShouldNotBeNull();
    }

    [Fact]
    public async Task Lease_with_an_empty_lanes_list_applies_no_filter()
    {
        await Store.EnqueueAsync(TestData.Job() with { Lane = "media" }, ["a"]);

        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), lanes: [])).ShouldNotBeNull();
    }

    [Fact]
    public async Task Retry_preserves_the_jobs_lane()
    {
        var job = await Store.EnqueueAsync(TestData.Job() with { Lane = "media" }, ["a"]);
        var lease = await LeaseOfAsync(Owner(), TimeSpan.FromMinutes(5));

        (await Store.ReleaseForRetryAsync(lease, "temporary error")).ShouldBeTrue();

        var current = await Store.GetAsync(job.TenantId, job.Id);
        current!.Lane.ShouldBe("media");
    }

    [Fact]
    public async Task QueryAsync_lane_filter_does_not_leak_another_tenants_job()
    {
        await Store.EnqueueAsync(TestData.Job(tenantId: "tenant-a") with { Lane = "media" }, ["a"]);
        var ownJob = await Store.EnqueueAsync(TestData.Job(tenantId: "tenant-b") with { Lane = "media" }, ["a"]);

        var results = await Store.QueryAsync(new JobQuery { TenantId = "tenant-b", Lane = "media" });

        results.ShouldHaveSingleItem();
        results[0].Id.ShouldBe(ownJob.Id);
    }

    [Fact]
    public async Task QueryAsync_filters_by_lane()
    {
        await Store.EnqueueAsync(TestData.Job() with { Lane = "default" }, ["a"]);
        var mediaJob = await Store.EnqueueAsync(TestData.Job() with { Lane = "media" }, ["a"]);

        var results = await Store.QueryAsync(new JobQuery { Lane = "media" });

        results.ShouldHaveSingleItem();
        results[0].Id.ShouldBe(mediaJob.Id);
    }

    [Fact]
    public async Task Queue_depth_is_empty_when_no_job_is_open()
        => (await Store.GetQueueDepthAsync()).ShouldBeEmpty();

    [Fact]
    public async Task Queue_depth_groups_pending_jobs_by_lane()
    {
        await Store.EnqueueAsync(TestData.Job() with { Lane = "default" }, ["a"]);
        await Store.EnqueueAsync(TestData.Job() with { Lane = "default" }, ["a"]);
        await Store.EnqueueAsync(TestData.Job() with { Lane = "media" }, ["a"]);

        var depth = await Store.GetQueueDepthAsync();

        Count(depth, "default", JobStatus.Pending).ShouldBe(2);
        Count(depth, "media", JobStatus.Pending).ShouldBe(1);
    }

    [Fact]
    public async Task Queue_depth_separates_the_open_statuses()
    {
        await Store.EnqueueAsync(TestData.Job(), ["a"]);
        await Store.EnqueueAsync(TestData.Job(), ["a"]);
        await Store.EnqueueAsync(TestData.Job(), ["a"]);

        // Lease twice: the first leased job is moved on to Running, so all
        // three open statuses are represented at once.
        var first = await LeaseOfAsync(Owner(), TimeSpan.FromMinutes(5));
        (await Store.MarkRunningAsync(first)).ShouldBeTrue();
        await LeaseAsync(Owner(), TimeSpan.FromMinutes(5));

        var depth = await Store.GetQueueDepthAsync();

        Count(depth, JobLanes.Default, JobStatus.Pending).ShouldBe(1);
        Count(depth, JobLanes.Default, JobStatus.Leased).ShouldBe(1);
        Count(depth, JobLanes.Default, JobStatus.Running).ShouldBe(1);
    }

    [Fact]
    public async Task Queue_depth_never_counts_a_terminal_status()
    {
        var first = await Store.EnqueueAsync(TestData.Job(), ["a"]);
        var second = await Store.EnqueueAsync(TestData.Job(), ["a"]);
        await Store.EnqueueAsync(TestData.Job(), ["a"]);

        // Whichever job the lease picks is the one completed; the other of the first two is cancelled.
        var completed = await LeaseOfAsync(Owner(), TimeSpan.FromMinutes(5));

        (await Store.CompleteAsync(
            completed,
            new JobCompletion
            {
                Status = JobStatus.Completed,
                CompletedAt = DateTimeOffset.UtcNow,
            })).ShouldBeTrue();

        var cancelled = completed.JobId == first.Id ? second : first;

        (await Store.CancelAsync(cancelled.TenantId, cancelled.Id)).ShouldBeTrue();

        var depth = await Store.GetQueueDepthAsync();

        depth.ShouldAllBe(static row =>
            row.Status == JobStatus.Pending || row.Status == JobStatus.Leased || row.Status == JobStatus.Running);
        depth.Sum(static row => row.Count).ShouldBe(1);
    }

    [Fact]
    public async Task Queue_depth_counts_every_tenants_jobs_together()
    {
        await Store.EnqueueAsync(TestData.Job(tenantId: "tenant-a"), ["a"]);
        await Store.EnqueueAsync(TestData.Job(tenantId: "tenant-b"), ["a"]);

        var depth = await Store.GetQueueDepthAsync();

        // Queue depth is an operator signal about the worker pool, which leases
        // across every tenant; it is deliberately NOT filtered or tagged by tenant.
        Count(depth, JobLanes.Default, JobStatus.Pending).ShouldBe(2);
    }

    [Fact]
    public async Task Queue_depth_drops_a_lane_once_its_last_job_finishes()
    {
        await Store.EnqueueAsync(TestData.Job() with { Lane = "media" }, ["a"]);
        var lease = await LeaseOfAsync(Owner(), TimeSpan.FromMinutes(5));

        (await Store.CompleteAsync(
            lease,
            new JobCompletion
            {
                Status = JobStatus.Completed,
                CompletedAt = DateTimeOffset.UtcNow,
            })).ShouldBeTrue();

        // A pair with no open jobs is omitted, not reported as zero.
        (await Store.GetQueueDepthAsync()).ShouldNotContain(static row => row.Lane == "media");
    }

    [Fact]
    public async Task Queue_depth_counts_a_job_released_for_retry_as_pending_again()
    {
        await Store.EnqueueAsync(TestData.Job(), ["a"]);
        var lease = await LeaseOfAsync(Owner(), TimeSpan.FromMinutes(5));

        (await Store.ReleaseForRetryAsync(lease, "temporary error")).ShouldBeTrue();

        var depth = await Store.GetQueueDepthAsync();

        Count(depth, JobLanes.Default, JobStatus.Pending).ShouldBe(1);
        Count(depth, JobLanes.Default, JobStatus.Leased).ShouldBe(0);
    }
}
