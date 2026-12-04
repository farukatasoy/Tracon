namespace Tracon.Testing.Contracts.Storage;

// The scenarios for leasing under one or more per-tenant caps.
public abstract partial class JobStoreContract
{
    [Fact]
    public async Task Lease_with_a_tenant_cap_skips_a_tenant_at_the_cap_and_leases_the_oldest_job_of_another()
    {
        // Tenant A holds the three oldest jobs, tenant B has one newer job: the plain order would give A
        // everything first.
        var oldest = await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 30), ["a"]);
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 20), ["a"]);
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 10), ["a"]);
        var other = await Store.EnqueueAsync(WorkflowJob("tenant-b", age: 5), ["a"]);

        var first = await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCap: WorkflowCap(1));
        var second = await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCap: WorkflowCap(1));
        var third = await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCap: WorkflowCap(1));

        first.ShouldNotBeNull().Id.ShouldBe(oldest.Id);
        second.ShouldNotBeNull().Id.ShouldBe(other.Id);
        third.ShouldBeNull();
    }

    [Fact]
    public async Task Lease_without_a_tenant_cap_gives_one_tenant_the_whole_queue_in_age_order()
    {
        // The same queue as above, leased the way it always was: the cap is what changes the order.
        var oldest = await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 30), ["a"]);
        var second = await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 20), ["a"]);
        await Store.EnqueueAsync(WorkflowJob("tenant-b", age: 5), ["a"]);

        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5)))!.Id.ShouldBe(oldest.Id);
        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5)))!.Id.ShouldBe(second.Id);
    }

    [Fact]
    public async Task Lease_with_a_tenant_cap_leases_up_to_the_cap_for_one_tenant()
    {
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 30), ["a"]);
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 20), ["a"]);
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 10), ["a"]);

        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCap: WorkflowCap(2))).ShouldNotBeNull();
        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCap: WorkflowCap(2))).ShouldNotBeNull();
        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCap: WorkflowCap(2))).ShouldBeNull();
    }

    [Fact]
    public async Task Lease_with_a_tenant_cap_counts_both_workflow_handler_keys_together()
    {
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 30, JobHandlerKeys.Workflow), ["a"]);
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 20, JobHandlerKeys.WorkflowRun), ["a"]);

        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCap: WorkflowCap(1))).ShouldNotBeNull();
        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCap: WorkflowCap(1))).ShouldBeNull();
    }

    [Fact]
    public async Task Lease_with_a_tenant_cap_still_leases_a_job_of_another_handler_key_of_a_tenant_at_the_cap()
    {
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 30), ["a"]);
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 20), ["a"]);
        var delivery = await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 10, JobHandlerKeys.WebhookDelivery), ["a"]);

        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCap: WorkflowCap(1))).ShouldNotBeNull();

        // The tenant is at the cap for workflows; the older workflow job is skipped, the delivery is not.
        var leased = await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCap: WorkflowCap(1));

        leased.ShouldNotBeNull().Id.ShouldBe(delivery.Id);
    }

    [Fact]
    public async Task Lease_with_a_tenant_cap_does_not_count_a_job_of_another_handler_key()
    {
        // A tenant's leased delivery is not a workflow: it does not use up the workflow cap.
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 30, JobHandlerKeys.WebhookDelivery), ["a"]);
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 20), ["a"]);

        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5))).ShouldNotBeNull();

        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCap: WorkflowCap(1))).ShouldNotBeNull();
    }

    [Fact]
    public async Task Lease_with_a_tenant_cap_counts_a_running_job()
    {
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 30), ["a"]);
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 20), ["a"]);

        var first = JobLease.Of((await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCap: WorkflowCap(1))).ShouldNotBeNull());
        (await Store.MarkRunningAsync(first)).ShouldBeTrue();

        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCap: WorkflowCap(1))).ShouldBeNull();
    }

    [Fact]
    public async Task Lease_with_a_tenant_cap_does_not_count_a_lease_that_has_expired()
    {
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 30), ["a"]);
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 20), ["a"]);

        (await LeaseAsync(Owner(), TimeSpan.FromMilliseconds(20), tenantCap: WorkflowCap(1))).ShouldNotBeNull();

        // The dead worker's lease no longer holds the tenant at the cap once it has run out: a job is leased again.
        await LeaseOnceExpiredAsync(Owner(), TimeSpan.FromMinutes(5), tenantCap: WorkflowCap(1));
    }

    [Fact]
    public async Task Lease_with_a_tenant_cap_does_not_count_the_leases_of_another_tenant()
    {
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 30), ["a"]);
        var other = await Store.EnqueueAsync(WorkflowJob("tenant-b", age: 20), ["a"]);

        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCap: WorkflowCap(1))).ShouldNotBeNull();

        // Tenant A holds its one lease; tenant B holds none, so its job is leased.
        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCap: WorkflowCap(1)))!.Id.ShouldBe(other.Id);
    }

    [Fact]
    public async Task Lease_with_a_tenant_cap_still_honors_the_lane_filter()
    {
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 30) with { Lane = "media" }, ["a"]);
        var inLane = await Store.EnqueueAsync(WorkflowJob("tenant-b", age: 20) with { Lane = "media" }, ["a"]);
        await Store.EnqueueAsync(WorkflowJob("tenant-c", age: 40), ["a"]);

        var leased = await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), ["media"], WorkflowCap(1));
        var next = await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), ["media"], WorkflowCap(1));

        leased.ShouldNotBeNull().Lane.ShouldBe("media");
        next.ShouldNotBeNull().Id.ShouldBe(inLane.Id);
        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), ["media"], WorkflowCap(1))).ShouldBeNull();
    }

    [Fact]
    public async Task Lease_with_a_tenant_cap_that_names_no_handler_key_or_no_room_is_refused()
    {
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 30), ["a"]);

        await Should.ThrowAsync<ArgumentException>(
            async () => await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCap: new JobTenantCap { HandlerKeys = [], MaxLeasedPerTenant = 1 }));
        await Should.ThrowAsync<ArgumentException>(
            async () => await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCap: WorkflowCap(0)));

        // Neither call leased the job.
        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5))).ShouldNotBeNull();
    }

    [Fact]
    public async Task Lease_with_two_tenant_caps_holds_a_tenant_to_each_cap_on_its_own()
    {
        var caps = new[] { WorkflowCap(1), MediaCap(1) };

        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 60), ["a"]);
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 50, JobHandlerKeys.AgentBatch), ["a"]);
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 40), ["a"]);
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 30, JobHandlerKeys.AgentBatch), ["a"]);
        var other = await Store.EnqueueAsync(WorkflowJob("tenant-b", age: 5), ["a"]);

        var first = await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCaps: caps);
        var second = await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCaps: caps);

        // Tenant A holds one workflow job and one media job: each cap has its own room, so both were leased.
        first.ShouldNotBeNull().HandlerKey.ShouldBe(JobHandlerKeys.Workflow);
        second.ShouldNotBeNull().HandlerKey.ShouldBe(JobHandlerKeys.AgentBatch);

        // Now tenant A is at both ceilings: its two remaining jobs are skipped and tenant B's is leased.
        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCaps: caps)).ShouldNotBeNull().Id.ShouldBe(other.Id);
        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCaps: caps)).ShouldBeNull();
    }

    [Fact]
    public async Task Lease_with_two_tenant_caps_does_not_count_one_caps_leases_against_the_other()
    {
        // Three media jobs against a media cap of one, behind a tenant that holds a workflow lease: the workflow lease is
        // not a media lease, so the first media job is leased, and the second waits on the media cap and not on the workflow one.
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 60), ["a"]);
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 50, JobHandlerKeys.AgentBatch), ["a"]);
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 40, JobHandlerKeys.AgentBatch), ["a"]);
        var caps = new[] { WorkflowCap(1), MediaCap(1) };

        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCaps: caps)).ShouldNotBeNull().HandlerKey.ShouldBe(JobHandlerKeys.Workflow);
        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCaps: caps)).ShouldNotBeNull().HandlerKey.ShouldBe(JobHandlerKeys.AgentBatch);
        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCaps: caps)).ShouldBeNull();
    }

    [Fact]
    public async Task Lease_with_two_tenant_caps_counts_the_keys_of_one_cap_together_and_not_with_the_other_cap()
    {
        // The media cap names two keys: a lease on either counts toward the same number.
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 60, JobHandlerKeys.AgentBatch), ["a"]);
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 50, JobHandlerKeys.AgentRun), ["a"]);
        var workflow = await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 40), ["a"]);
        var caps = new[] { WorkflowCap(1), MediaCap(1) };

        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCaps: caps)).ShouldNotBeNull().HandlerKey.ShouldBe(JobHandlerKeys.AgentBatch);

        // The second media job is skipped (the media cap is full), and the younger workflow job is leased instead.
        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCaps: caps)).ShouldNotBeNull().Id.ShouldBe(workflow.Id);
        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCaps: caps)).ShouldBeNull();
    }

    [Fact]
    public async Task Lease_with_three_tenant_caps_holds_each_key_set_to_its_own_number()
    {
        var caps = new[] { WorkflowCap(2), MediaCap(1), ReportCap(1) };

        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 90, JobHandlerKeys.Eval), ["a"]);
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 80, JobHandlerKeys.Eval), ["a"]);
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 70), ["a"]);
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 60, JobHandlerKeys.WorkflowRun), ["a"]);
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 50), ["a"]);

        var leased = new List<string>();

        for (var round = 0; round < 6; round++)
        {
            var job = await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCaps: caps);

            if (job is null)
            {
                break;
            }

            leased.Add(job.HandlerKey);
        }

        // One report job (the second is held back), two workflow jobs of the two keys (the third is held back).
        leased.Count(static key => string.Equals(key, JobHandlerKeys.Eval, StringComparison.Ordinal)).ShouldBe(1);
        leased.Count(static key => key is JobHandlerKeys.Workflow or JobHandlerKeys.WorkflowRun).ShouldBe(2);
        leased.Count.ShouldBe(3);
    }

    [Fact]
    public async Task Lease_with_two_tenant_caps_serves_a_tenant_at_a_cap_a_job_of_a_key_no_cap_names()
    {
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 60), ["a"]);
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 50), ["a"]);
        var delivery = await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 40, JobHandlerKeys.WebhookDelivery), ["a"]);
        var caps = new[] { WorkflowCap(1), MediaCap(1) };

        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCaps: caps)).ShouldNotBeNull();
        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCaps: caps)).ShouldNotBeNull().Id.ShouldBe(delivery.Id);
    }

    [Fact]
    public async Task Lease_with_two_tenant_caps_does_not_count_the_leases_of_another_tenant_under_either_cap()
    {
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 60), ["a"]);
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 50, JobHandlerKeys.AgentBatch), ["a"]);
        var workflowOfB = await Store.EnqueueAsync(WorkflowJob("tenant-b", age: 40), ["a"]);
        var mediaOfB = await Store.EnqueueAsync(WorkflowJob("tenant-b", age: 30, JobHandlerKeys.AgentBatch), ["a"]);
        var caps = new[] { WorkflowCap(1), MediaCap(1) };

        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCaps: caps)).ShouldNotBeNull();
        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCaps: caps)).ShouldNotBeNull();

        // Tenant A holds one job under each cap; tenant B holds none under either, so both of its jobs are leased.
        var rest = new[]
        {
            (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCaps: caps)).ShouldNotBeNull().Id,
            (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCaps: caps)).ShouldNotBeNull().Id,
        };

        rest.ShouldBe([workflowOfB.Id, mediaOfB.Id], ignoreOrder: true);
    }

    [Fact]
    public async Task Lease_with_a_tenant_cap_counts_a_key_it_names_twice_once()
    {
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 60), ["a"]);
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 50), ["a"]);
        var twice = new JobTenantCap { HandlerKeys = [JobHandlerKeys.Workflow, JobHandlerKeys.Workflow], MaxLeasedPerTenant = 2 };

        // One lease is one job: a key written twice in a cap does not make it count double and stop the tenant at one.
        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCaps: [twice])).ShouldNotBeNull();
        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCaps: [twice])).ShouldNotBeNull();
        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCaps: [twice])).ShouldBeNull();
    }

    [Fact]
    public async Task Lease_with_a_tenant_cap_counts_a_key_it_names_twice_in_another_letter_case_once()
    {
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 60), ["a"]);
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 50), ["a"]);
        var twice = new JobTenantCap { HandlerKeys = [JobHandlerKeys.Workflow, JobHandlerKeys.Workflow.ToUpperInvariant()], MaxLeasedPerTenant = 2 };

        // A database that ignores letter case finds each held job under both spellings; counted twice, one lease would
        // already stand for the ceiling of two and the second job would wait.
        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCaps: [twice])).ShouldNotBeNull();
        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCaps: [twice])).ShouldNotBeNull();
        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCaps: [twice])).ShouldBeNull();
    }

    [Fact]
    public async Task Lease_with_tenant_caps_that_name_one_key_in_two_letter_cases_is_refused()
    {
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 30), ["a"]);

        // One key to a database that ignores letter case, so two numbers for one job. Every store refuses it alike.
        var spelledTwice = new[]
        {
            new JobTenantCap { HandlerKeys = [JobHandlerKeys.Workflow], MaxLeasedPerTenant = 1 },
            new JobTenantCap { HandlerKeys = [JobHandlerKeys.Workflow.ToUpperInvariant()], MaxLeasedPerTenant = 2 },
        };

        await Should.ThrowAsync<ArgumentException>(
            async () => await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCaps: spelledTwice));

        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5))).ShouldNotBeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Lease_with_a_tenant_cap_that_names_a_blank_handler_key_is_refused(string blank)
    {
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 30), ["a"]);

        await Should.ThrowAsync<ArgumentException>(
            async () => await LeaseAsync(
                Owner(),
                TimeSpan.FromMinutes(5),
                tenantCaps: [new JobTenantCap { HandlerKeys = [JobHandlerKeys.Workflow, blank], MaxLeasedPerTenant = 1 }]));

        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5))).ShouldNotBeNull();
    }

    [Fact]
    public async Task Lease_with_an_empty_list_of_tenant_caps_applies_none()
    {
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 60), ["a"]);
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 50), ["a"]);

        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCaps: [])).ShouldNotBeNull();
        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCaps: [])).ShouldNotBeNull();
    }

    [Fact]
    public async Task Lease_with_tenant_caps_that_share_a_handler_key_is_refused()
    {
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 30), ["a"]);

        var overlapping = new[]
        {
            WorkflowCap(1),
            new JobTenantCap { HandlerKeys = [JobHandlerKeys.AgentBatch, JobHandlerKeys.WorkflowRun], MaxLeasedPerTenant = 1 },
        };

        var refusal = await Should.ThrowAsync<ArgumentException>(
            async () => await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCaps: overlapping));

        // The message names the key, so a host can find which two ceilings collide.
        refusal.Message.ShouldContain(JobHandlerKeys.WorkflowRun);

        // The call leased nothing.
        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5))).ShouldNotBeNull();
    }

    [Fact]
    public async Task Lease_with_a_tenant_cap_list_that_holds_a_null_or_a_broken_cap_is_refused()
    {
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 30), ["a"]);

        await Should.ThrowAsync<ArgumentException>(
            async () => await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCaps: [WorkflowCap(1), null!]));
        await Should.ThrowAsync<ArgumentException>(
            async () => await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCaps: [WorkflowCap(1), MediaCap(0)]));
        await Should.ThrowAsync<ArgumentException>(
            async () => await LeaseAsync(
                Owner(),
                TimeSpan.FromMinutes(5),
                tenantCaps: [WorkflowCap(1), new JobTenantCap { HandlerKeys = [], MaxLeasedPerTenant = 1 }]));

        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5))).ShouldNotBeNull();
    }

    [Fact]
    public async Task Lease_with_two_tenant_caps_does_not_count_a_lease_that_has_expired_under_either_cap()
    {
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 60), ["a"]);
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 50), ["a"]);
        var caps = new[] { WorkflowCap(1), MediaCap(1) };

        (await LeaseAsync(Owner(), TimeSpan.FromMilliseconds(20), tenantCaps: caps)).ShouldNotBeNull();

        // The dead worker's lease no longer holds the tenant at the workflow cap once it has run out.
        await LeaseOnceExpiredWithCapsAsync(Owner(), TimeSpan.FromMinutes(5), caps);
    }

    [Fact]
    public async Task Lease_with_two_tenant_caps_still_honors_the_lane_filter()
    {
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 30) with { Lane = "media" }, ["a"]);
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 20, JobHandlerKeys.AgentBatch) with { Lane = "media" }, ["a"]);
        await Store.EnqueueAsync(WorkflowJob("tenant-c", age: 40), ["a"]);
        var caps = new[] { WorkflowCap(1), MediaCap(1) };

        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), ["media"], tenantCaps: caps)).ShouldNotBeNull().Lane.ShouldBe("media");
        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), ["media"], tenantCaps: caps)).ShouldNotBeNull().Lane.ShouldBe("media");
        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), ["media"], tenantCaps: caps)).ShouldBeNull();
    }

    /// <summary>
    /// Two spellings of one tenant use one share of the cap.
    /// </summary>
    /// <remarks>
    /// The cap exists to stop one tenant from taking every worker. A store that counts the raw text lets a
    /// tenant that writes its identifier in two spellings take twice its share.
    /// </remarks>
    [Fact]
    public async Task Lease_with_a_tenant_cap_counts_two_spellings_of_one_tenant_together()
    {
        await Store.EnqueueAsync(WorkflowJob("Tenant-A", age: 30), ["a"]);
        await Store.EnqueueAsync(WorkflowJob("tenant-a", age: 20), ["a"]);

        var leased = (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCap: WorkflowCap(1))).ShouldNotBeNull();

        leased.TenantId.ShouldBe("tenant-a");
        (await LeaseAsync(Owner(), TimeSpan.FromMinutes(5), tenantCap: WorkflowCap(1))).ShouldBeNull();
    }
}
