using Tracon.Testing.Contracts.Internal;

namespace Tracon.Testing.Contracts.Storage;

// The scenarios for releasing, cancelling and finalizing a leased job, and for the
// lease fencing that keeps a stale or foreign worker from changing the current attempt.
public abstract partial class JobStoreContract
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReleaseInterruptedAsync_returns_to_pending_and_gives_the_attempt_back(bool running)
    {
        var job = await Store.EnqueueAsync(TestData.Job(), ["a"]);
        var first = await LeaseOfAsync(Owner(), TimeSpan.FromMinutes(5));

        first.Attempt.ShouldBe(1);

        if (running)
        {
            (await Store.MarkRunningAsync(first)).ShouldBeTrue();
        }

        var before = (await Store.GetAsync(job.TenantId, job.Id)).ShouldNotBeNull();

        (await Store.ReleaseInterruptedAsync(first)).ShouldBeTrue();

        var released = (await Store.GetAsync(job.TenantId, job.Id)).ShouldNotBeNull();

        released.Status.ShouldBe(JobStatus.Pending);
        released.Attempt.ShouldBe(0, "the attempt the lease counted is given back");
        released.StartedAt.ShouldNotBeNull("the time of the first lease stays: the job was taken once");
        released.StartedAt.ShouldBe(before.StartedAt);
        released.LeaseOwner.ShouldBeNull();
        released.LeaseUntil.ShouldBeNull();
        released.ErrorMessage.ShouldBeNull();
        released.ScheduledFor.ShouldBe(before.ScheduledFor);

        // The next lease counts the same attempt again, so a job limited to one attempt still has it.
        var second = await LeaseOfAsync(Owner(), TimeSpan.FromMinutes(5));

        second.Attempt.ShouldBe(first.Attempt);
    }

    [Fact]
    public async Task ReleaseInterruptedAsync_keeps_the_last_error_and_gives_back_only_the_attempt_it_ends()
    {
        // A job that failed once and was released for another attempt carries that attempt and its error. The
        // interrupted one is the second: only it is given back.
        var job = await Store.EnqueueAsync(TestData.Job(), ["a"]);
        var owner = Owner();
        var first = await LeaseOfAsync(owner, TimeSpan.FromMinutes(5));

        (await Store.ReleaseForRetryAsync(first, "temporary error")).ShouldBeTrue();

        var second = await LeaseOfAsync(owner, TimeSpan.FromMinutes(5));

        second.Attempt.ShouldBe(2);
        (await Store.ReleaseInterruptedAsync(second)).ShouldBeTrue();

        var released = (await Store.GetAsync(job.TenantId, job.Id)).ShouldNotBeNull();

        released.Status.ShouldBe(JobStatus.Pending);
        released.Attempt.ShouldBe(1);
        released.ErrorMessage.ShouldBe("temporary error");
    }

    [Fact]
    public async Task ReleaseInterruptedAsync_is_fenced_by_the_lease_like_every_write_of_a_holder()
    {
        var job = await Store.EnqueueAsync(TestData.Job(), ["a"]);
        var owner = Owner();
        var stale = await LeaseOfAsync(owner, TimeSpan.FromMilliseconds(20));
        var current = JobLease.Of(await LeaseOnceExpiredAsync(owner, TimeSpan.FromMinutes(5)));

        current.Attempt.ShouldBe(stale.Attempt + 1);

        // An earlier attempt of the same worker, another worker, and a job that was never queued.
        (await Store.ReleaseInterruptedAsync(stale)).ShouldBeFalse();
        (await Store.ReleaseInterruptedAsync(current with { Owner = Owner() })).ShouldBeFalse();
        (await Store.ReleaseInterruptedAsync(current with { JobId = Guid.NewGuid() })).ShouldBeFalse();

        var record = (await Store.GetAsync(job.TenantId, job.Id)).ShouldNotBeNull();

        record.Status.ShouldBe(JobStatus.Leased);
        record.Attempt.ShouldBe(current.Attempt, "a write that is not the holder's gave an attempt back");
        record.LeaseOwner.ShouldBe(current.Owner);

        (await Store.MarkRunningAsync(current)).ShouldBeTrue();
    }

    [Fact]
    public async Task ReleaseInterruptedAsync_gives_the_attempt_back_once()
    {
        var job = await Store.EnqueueAsync(TestData.Job(), ["a"]);
        var lease = await LeaseOfAsync(Owner(), TimeSpan.FromMinutes(5));

        (await Store.ReleaseInterruptedAsync(lease)).ShouldBeTrue();
        (await Store.ReleaseInterruptedAsync(lease)).ShouldBeFalse();

        (await Store.GetAsync(job.TenantId, job.Id))!.Attempt.ShouldBe(0);
    }

    [Fact]
    public async Task A_closed_job_is_changed_by_no_interrupted_release()
    {
        // A cancelled job never returns to the queue, and a finished one keeps the attempt it finished on.
        var cancelled = await Store.EnqueueAsync(TestData.Job(), ["a"]);
        var cancelledLease = await LeaseOfAsync(Owner(), TimeSpan.FromMinutes(5));

        (await Store.CancelAsync(cancelled.TenantId, cancelled.Id)).ShouldBeTrue();
        (await Store.ReleaseInterruptedAsync(cancelledLease)).ShouldBeFalse();

        var cancelledNow = (await Store.GetAsync(cancelled.TenantId, cancelled.Id)).ShouldNotBeNull();

        cancelledNow.Status.ShouldBe(JobStatus.Cancelled);
        cancelledNow.Attempt.ShouldBe(1);

        var finished = await Store.EnqueueAsync(TestData.Job(), ["b"]);
        var finishedLease = await LeaseOfAsync(Owner(), TimeSpan.FromMinutes(5));

        (await Store.CompleteAsync(finishedLease, new JobCompletion { Status = JobStatus.Completed, CompletedAt = DateTimeOffset.UtcNow })).ShouldBeTrue();
        (await Store.ReleaseInterruptedAsync(finishedLease)).ShouldBeFalse();

        var finishedNow = (await Store.GetAsync(finished.TenantId, finished.Id)).ShouldNotBeNull();

        finishedNow.Status.ShouldBe(JobStatus.Completed);
        finishedNow.Attempt.ShouldBe(1);
        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5))).ShouldBeNull();
    }

    [Fact]
    public async Task A_job_released_after_an_interruption_keeps_its_place_in_the_queue()
    {
        // Two jobs, the older one released after an interruption: it is still the older one, so it is leased first.
        var older = await Store.EnqueueAsync(TestData.Job(scheduledFor: DateTimeOffset.UtcNow.AddMinutes(-20)), ["a"]);
        var newer = await Store.EnqueueAsync(TestData.Job(scheduledFor: DateTimeOffset.UtcNow.AddMinutes(-10)), ["b"]);
        var lease = await LeaseOfAsync(Owner(), TimeSpan.FromMinutes(5));

        lease.JobId.ShouldBe(older.Id);
        (await Store.ReleaseInterruptedAsync(lease)).ShouldBeTrue();

        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5)))!.Id.ShouldBe(older.Id);
        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5)))!.Id.ShouldBe(newer.Id);
    }

    [Fact]
    public async Task A_cancelled_job_is_changed_by_neither_completion_nor_release()
    {
        // A handler that throws after its job was cancelled reaches the
        // worker's failure path. Before the store refused these writes, the
        // cancelled job became Failed (last attempt) or Pending — and ran again.
        var job = await Store.EnqueueAsync(TestData.Job(), ["a"]);
        var lease = await LeaseOfAsync(Owner(), TimeSpan.FromMinutes(5));

        (await Store.CancelAsync(job.TenantId, job.Id)).ShouldBeTrue();

        (await Store.CompleteAsync(
            lease,
            new JobCompletion
            {
                Status = JobStatus.Failed,
                CompletedAt = DateTimeOffset.UtcNow,
                ErrorMessage = "thrown after the cancel",
            })).ShouldBeFalse();

        (await Store.ReleaseForRetryAsync(lease, "thrown after the cancel")).ShouldBeFalse();
        (await Store.MarkRunningAsync(lease)).ShouldBeFalse();

        var current = await Store.GetAsync(job.TenantId, job.Id);
        current!.Status.ShouldBe(JobStatus.Cancelled);
        current.ErrorMessage.ShouldBeNull();
        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5))).ShouldBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cancelled_job_shows_no_lease_owner_or_end(bool running)
    {
        // Cancelling gives the lease up: a record that kept the worker and the end of the lease would show a job that is
        // closed as one that somebody still holds, and the tenant cap and the queue views read those columns.
        var job = await Store.EnqueueAsync(TestData.Job(), ["a"]);
        var owner = Owner();
        var lease = await LeaseOfAsync(owner, TimeSpan.FromMinutes(5));

        if (running)
        {
            (await Store.MarkRunningAsync(lease)).ShouldBeTrue();
        }

        var held = (await Store.GetAsync(job.TenantId, job.Id)).ShouldNotBeNull();

        held.LeaseOwner.ShouldBe(owner, "the lease must be visible before the cancel, or the test proves nothing");
        held.LeaseUntil.ShouldNotBeNull();

        (await Store.CancelAsync(job.TenantId, job.Id)).ShouldBeTrue();

        var cancelled = (await Store.GetAsync(job.TenantId, job.Id)).ShouldNotBeNull();

        cancelled.Status.ShouldBe(JobStatus.Cancelled);
        cancelled.LeaseOwner.ShouldBeNull();
        cancelled.LeaseUntil.ShouldBeNull();
    }

    [Fact]
    public async Task A_finished_job_is_not_finalized_a_second_time()
    {
        var job = await Store.EnqueueAsync(TestData.Job(), ["a"]);
        var lease = await LeaseOfAsync(Owner(), TimeSpan.FromMinutes(5));

        (await Store.CompleteAsync(lease, new JobCompletion { Status = JobStatus.Completed, CompletedAt = DateTimeOffset.UtcNow })).ShouldBeTrue();
        (await Store.CompleteAsync(
            lease,
            new JobCompletion
            {
                Status = JobStatus.Failed,
                CompletedAt = DateTimeOffset.UtcNow,
                ErrorMessage = "late",
            })).ShouldBeFalse();

        var current = await Store.GetAsync(job.TenantId, job.Id);
        current!.Status.ShouldBe(JobStatus.Completed);
        current.ErrorMessage.ShouldBeNull();
    }

    [Fact]
    public async Task A_worker_that_lost_its_lease_cannot_close_the_new_owners_attempt()
    {
        // A worker that stalls past its lease (a long pause, a network cut) comes back
        // and writes its outcome. Another worker has leased the job since; the stalled
        // worker's write must not close the attempt that is running.
        var job = await Store.EnqueueAsync(TestData.Job(), ["a"]);
        var stalled = await LeaseOfAsync(Owner(), TimeSpan.FromMilliseconds(20));

        var holder = JobLease.Of(await LeaseOnceExpiredAsync(Owner(), TimeSpan.FromMinutes(5)));
        (await Store.MarkRunningAsync(holder)).ShouldBeTrue();

        (await Store.CompleteAsync(stalled, new JobCompletion { Status = JobStatus.Completed, CompletedAt = DateTimeOffset.UtcNow })).ShouldBeFalse();

        var current = (await Store.GetAsync(job.TenantId, job.Id)).ShouldNotBeNull();

        current.Status.ShouldBe(JobStatus.Running);
        current.LeaseOwner.ShouldBe(holder.Owner);
        current.Attempt.ShouldBe(holder.Attempt);
        current.CompletedAt.ShouldBeNull();

        // The holder is not locked out by the refused write.
        (await Store.CompleteAsync(holder, new JobCompletion { Status = JobStatus.Completed, CompletedAt = DateTimeOffset.UtcNow })).ShouldBeTrue();
        (await Store.GetAsync(job.TenantId, job.Id))!.Status.ShouldBe(JobStatus.Completed);
    }

    [Fact]
    public async Task A_stale_attempt_of_the_same_owner_cannot_complete_the_new_attempt()
    {
        // The worker identity is the same process-wide, so a worker that leases a job
        // again is the SAME owner: only the attempt number tells its two attempts apart.
        var job = await Store.EnqueueAsync(TestData.Job(), ["a"]);
        var owner = Owner();
        var stale = await LeaseOfAsync(owner, TimeSpan.FromMilliseconds(20));

        var current = JobLease.Of(await LeaseOnceExpiredAsync(owner, TimeSpan.FromMinutes(5)));

        current.Owner.ShouldBe(stale.Owner);
        current.Attempt.ShouldBe(stale.Attempt + 1);

        (await Store.MarkRunningAsync(stale)).ShouldBeFalse();
        (await Store.RenewLeaseAsync(stale, TimeSpan.FromMinutes(5))).ShouldBeFalse();
        (await Store.CompleteAsync(stale, new JobCompletion { Status = JobStatus.Completed, CompletedAt = DateTimeOffset.UtcNow })).ShouldBeFalse();
        (await Store.ReleaseForRetryAsync(stale, "stale")).ShouldBeFalse();

        var record = (await Store.GetAsync(job.TenantId, job.Id)).ShouldNotBeNull();

        record.Status.ShouldBe(JobStatus.Leased);
        record.Attempt.ShouldBe(current.Attempt);
        record.ErrorMessage.ShouldBeNull();

        (await Store.MarkRunningAsync(current)).ShouldBeTrue();
    }

    [Fact]
    public async Task A_worker_that_lost_its_lease_cannot_return_the_job_to_the_queue()
    {
        var job = await Store.EnqueueAsync(TestData.Job(), ["a"]);
        var stalled = await LeaseOfAsync(Owner(), TimeSpan.FromMilliseconds(20));

        var holder = JobLease.Of(await LeaseOnceExpiredAsync(Owner(), TimeSpan.FromMinutes(5)));
        (await Store.MarkRunningAsync(holder)).ShouldBeTrue();

        (await Store.ReleaseForRetryAsync(stalled, "stalled worker's failure")).ShouldBeFalse();

        var current = (await Store.GetAsync(job.TenantId, job.Id)).ShouldNotBeNull();

        current.Status.ShouldBe(JobStatus.Running);
        current.LeaseOwner.ShouldBe(holder.Owner);
        current.ErrorMessage.ShouldBeNull();

        // Not back in the queue: no third worker can take it.
        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5))).ShouldBeNull();
    }

    [Fact]
    public async Task A_released_attempt_cannot_touch_the_attempt_that_replaced_it()
    {
        // A job released for another attempt is leasable at once, and the worker that
        // released it can lease it again before the first attempt has finished returning.
        var job = await Store.EnqueueAsync(TestData.Job(), ["a"]);
        var owner = Owner();
        var first = await LeaseOfAsync(owner, TimeSpan.FromMinutes(5));

        (await Store.ReleaseForRetryAsync(first, "try again")).ShouldBeTrue();

        var second = await LeaseOfAsync(owner, TimeSpan.FromMinutes(5));

        second.Attempt.ShouldBe(first.Attempt + 1);

        (await Store.CompleteAsync(first, new JobCompletion { Status = JobStatus.Completed, CompletedAt = DateTimeOffset.UtcNow })).ShouldBeFalse();
        (await Store.ReleaseForRetryAsync(first, "again")).ShouldBeFalse();
        (await Store.RenewLeaseAsync(first, TimeSpan.FromMinutes(5))).ShouldBeFalse();

        var record = (await Store.GetAsync(job.TenantId, job.Id)).ShouldNotBeNull();

        record.Status.ShouldBe(JobStatus.Leased);
        record.Attempt.ShouldBe(second.Attempt);
        (await Store.MarkRunningAsync(second)).ShouldBeTrue();
    }

    [Fact]
    public async Task Renewing_a_lease_extends_it_only_for_the_attempt_that_holds_it()
    {
        var job = await Store.EnqueueAsync(TestData.Job(), ["a"]);
        var lease = await LeaseOfAsync(Owner(), TimeSpan.FromSeconds(30));
        var before = (await Store.GetAsync(job.TenantId, job.Id))!.LeaseUntil.ShouldNotBeNull();

        (await Store.RenewLeaseAsync(lease, TimeSpan.FromMinutes(10))).ShouldBeTrue();

        (await Store.GetAsync(job.TenantId, job.Id))!.LeaseUntil.ShouldNotBeNull().ShouldBeGreaterThan(before);

        // The worker renews for as long as its handler runs, so a Running job's lease is renewed too.
        (await Store.MarkRunningAsync(lease)).ShouldBeTrue();
        (await Store.RenewLeaseAsync(lease, TimeSpan.FromMinutes(10))).ShouldBeTrue();

        (await Store.RenewLeaseAsync(lease with { Owner = Owner() }, TimeSpan.FromMinutes(10))).ShouldBeFalse();
        (await Store.RenewLeaseAsync(lease with { Attempt = lease.Attempt + 1 }, TimeSpan.FromMinutes(10))).ShouldBeFalse();
        (await Store.RenewLeaseAsync(lease with { JobId = Guid.NewGuid() }, TimeSpan.FromMinutes(10))).ShouldBeFalse();
    }

    [Fact]
    public async Task Renewing_the_lease_of_a_cancelled_or_finished_job_returns_false()
    {
        // Cancelling clears the lease, so a worker that renews it learns the job is
        // no longer its own.
        var cancelled = await Store.EnqueueAsync(TestData.Job(), ["a"]);
        var cancelledLease = await LeaseOfAsync(Owner(), TimeSpan.FromMinutes(5));

        (await Store.CancelAsync(cancelled.TenantId, cancelled.Id)).ShouldBeTrue();
        (await Store.RenewLeaseAsync(cancelledLease, TimeSpan.FromMinutes(5))).ShouldBeFalse();

        var finished = await Store.EnqueueAsync(TestData.Job(), ["a"]);
        var finishedLease = await LeaseOfAsync(Owner(), TimeSpan.FromMinutes(5));

        finishedLease.JobId.ShouldBe(finished.Id);
        (await Store.CompleteAsync(finishedLease, new JobCompletion { Status = JobStatus.Completed, CompletedAt = DateTimeOffset.UtcNow })).ShouldBeTrue();
        (await Store.RenewLeaseAsync(finishedLease, TimeSpan.FromMinutes(5))).ShouldBeFalse();
    }

    [Fact]
    public async Task Completing_or_releasing_with_another_workers_lease_changes_nothing()
    {
        // Same job, same attempt, different owner: the attempt number alone does not name a lease.
        var job = await Store.EnqueueAsync(TestData.Job(), ["a"]);
        var lease = await LeaseOfAsync(Owner(), TimeSpan.FromMinutes(5));
        var other = lease with { Owner = Owner() };

        (await Store.MarkRunningAsync(lease)).ShouldBeTrue();

        (await Store.CompleteAsync(other, new JobCompletion { Status = JobStatus.Completed, CompletedAt = DateTimeOffset.UtcNow })).ShouldBeFalse();
        (await Store.ReleaseForRetryAsync(other, "not mine")).ShouldBeFalse();

        var current = (await Store.GetAsync(job.TenantId, job.Id)).ShouldNotBeNull();

        current.Status.ShouldBe(JobStatus.Running);
        current.LeaseOwner.ShouldBe(lease.Owner);
        current.ErrorMessage.ShouldBeNull();
        current.CompletedAt.ShouldBeNull();
    }

    [Fact]
    public async Task A_worker_whose_name_differs_only_in_letter_case_does_not_hold_the_lease()
    {
        // The caller picks the worker name (JobLeaseRequest.Owner), so "Worker-A" and "worker-a" are two workers. A store
        // that compares the owner with the rules of a case-insensitive column lets the second one renew, start, complete
        // and release the first one's lease.
        var job = await Store.EnqueueAsync(TestData.Job(), ["a"]);
        var lease = await LeaseOfAsync($"Worker-{Guid.NewGuid():N}", TimeSpan.FromMinutes(5));
        var lookalike = lease with { Owner = lease.Owner.ToLowerInvariant() };

        string.Equals(lookalike.Owner, lease.Owner, StringComparison.Ordinal).ShouldBeFalse();
        (await Store.RenewLeaseAsync(lookalike, TimeSpan.FromMinutes(5))).ShouldBeFalse();
        (await Store.MarkRunningAsync(lookalike)).ShouldBeFalse();
        (await Store.CompleteAsync(lookalike, new JobCompletion { Status = JobStatus.Completed, CompletedAt = DateTimeOffset.UtcNow })).ShouldBeFalse();
        (await Store.ReleaseForRetryAsync(lookalike, "not mine")).ShouldBeFalse();

        var current = (await Store.GetAsync(job.TenantId, job.Id)).ShouldNotBeNull();

        current.Status.ShouldBe(JobStatus.Leased);
        current.LeaseOwner.ShouldBe(lease.Owner);
        current.ErrorMessage.ShouldBeNull();

        // The worker that holds the lease is not locked out by the refused writes.
        (await Store.MarkRunningAsync(lease)).ShouldBeTrue();
        (await Store.CompleteAsync(lease, new JobCompletion { Status = JobStatus.Completed, CompletedAt = DateTimeOffset.UtcNow })).ShouldBeTrue();
    }

    [Fact]
    public async Task Only_one_of_two_concurrent_completions_of_the_same_lease_is_applied()
    {
        // The window two overlapping completions need is a few instructions wide in a store that checks the lease and
        // then writes: the two callers start on threads of their own, released together, and the pair runs against a
        // fresh job many times, so a store that is not atomic loses a round and not only once in a while.
        for (var round = 0; round < ConcurrentRounds; round++)
        {
            var job = await Store.EnqueueAsync(TestData.Job(), ["a"]);
            var lease = await LeaseOfAsync(Owner(), TimeSpan.FromMinutes(5));
            (await Store.MarkRunningAsync(lease)).ShouldBeTrue();

            var completed = new JobCompletion { Status = JobStatus.Completed, CompletedAt = DateTimeOffset.UtcNow };
            var failed = new JobCompletion { Status = JobStatus.Failed, CompletedAt = DateTimeOffset.UtcNow, ErrorMessage = "second writer" };

            var results = SimultaneousCalls.Run(
                2,
                index => Store.CompleteAsync(lease, index == 0 ? completed : failed).AsTask().GetAwaiter().GetResult());

            results.Count(static applied => applied).ShouldBe(1, $"round {round}: both completions were applied, or neither");

            var current = (await Store.GetAsync(job.TenantId, job.Id)).ShouldNotBeNull();

            // The record is the winner's, whole: not one writer's status with the other's message.
            if (current.Status == JobStatus.Completed)
            {
                current.ErrorMessage.ShouldBeNull($"round {round}");
            }
            else
            {
                current.Status.ShouldBe(JobStatus.Failed, $"round {round}");
                current.ErrorMessage.ShouldBe("second writer", $"round {round}");
            }
        }
    }
}
