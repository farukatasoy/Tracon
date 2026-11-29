namespace Tracon.Tests.Differential;

/// <summary>
/// The differential suite every store implementation runs: the same generated sequences, the same hand-written model.
/// </summary>
/// <remarks>
/// <para>
/// A provider derives one class, supplies its stores in <see cref="CreateStoresAsync"/> and names its documented
/// differences in <see cref="ProviderTraits"/>. A sequence that a store answers differently from the model fails with
/// the step, both observations and the CsCheck seed that replays it
/// (<c>TRACON_DIFF_SEED=&lt;seed&gt;</c>).
/// </para>
/// <para>
/// This is the I-12 check: the four stores give one answer to one sequence of calls. It compares against a model that
/// is not derived from any store, so a mistake all four share does not stay hidden behind their agreement.
/// </para>
/// </remarks>
public abstract partial class StoreDifferentialSuite
{
    /// <summary>Gets the sequence count one state machine runs when the environment does not set one.</summary>
    protected virtual long Iterations => 120;

    /// <summary>Creates the stores under test, empty enough that sequences in their own tenants do not meet.</summary>
    /// <returns>The stores of the provider.</returns>
    internal abstract ValueTask<DifferentialStores> CreateStoresAsync();

    /// <summary>
    /// Runs session writers at the same time and checks that some serial order of the model explains every result: one
    /// create wins, one update from a version wins, a save never loses to a stale write.
    /// </summary>
    /// <returns>The completion task.</returns>
    [Fact]
    public async Task Session_store_races_have_a_serial_explanation()
        => await new SessionStateMachine().CheckConcurrentAsync(await CreateStoresAsync(), Iterations, RaceRepeats);

    /// <summary>
    /// Runs idempotency reservations, completions and releases at the same time and checks that some serial order of the
    /// model explains every result: only one reservation of a free key wins.
    /// </summary>
    /// <returns>The completion task.</returns>
    [Fact]
    public async Task Idempotency_store_races_have_a_serial_explanation()
        => await new IdempotencyStateMachine().CheckConcurrentAsync(await CreateStoresAsync(), Iterations, RaceRepeats);

    /// <summary>
    /// Runs API key revocations and uses at the same time and checks that some serial order of the model explains every
    /// result: of two revocations of one key only one reports it.
    /// </summary>
    /// <returns>The completion task.</returns>
    [Fact]
    public async Task ApiKey_store_races_have_a_serial_explanation()
        => await new ApiKeyStateMachine().CheckConcurrentAsync(await CreateStoresAsync(), Iterations, RaceRepeats);

    /// <summary>Gets how many times each generated race runs; a race that fails once in many is found by running it again.</summary>
    protected virtual int RaceRepeats => 4;

    /// <summary>Checks the run store against the model.</summary>
    /// <returns>The completion task.</returns>
    [Fact]
    public async Task Run_store_agrees_with_the_model()
        => await new RunStateMachine().CheckAsync(await CreateStoresAsync(), Iterations);

    /// <summary>
    /// Replays three runs of one label value that start at the same instant and asks for the newest run of the value, several
    /// times, each time with new run identifiers: the run with the largest identifier as text wins in every store.
    /// </summary>
    /// <returns>The completion task.</returns>
    [Fact]
    public async Task Run_store_breaks_a_tie_of_start_times_with_the_identifier_text()
    {
        var stores = await CreateStoresAsync();

        for (var replay = 0; replay < 12; replay++)
        {
            await new RunStateMachine().ReplayAsync(RunDirectedPlans.NewestRunOfEqualStarts, stores);
        }
    }

    /// <summary>
    /// Runs run starts, event appends, completions and reads at the same time, each under an ambient tenant of its own, and
    /// checks that some serial order of the model explains every result: one append wins a sequence number, a completion is
    /// final, and a read never sees half of a write.
    /// </summary>
    /// <returns>The completion task.</returns>
    [Fact]
    public async Task Run_store_races_have_a_serial_explanation()
        => await new RunStateMachine().CheckConcurrentAsync(await CreateStoresAsync(), Iterations, RaceRepeats);

    /// <summary>Checks the API key store against the model.</summary>
    /// <returns>The completion task.</returns>
    [Fact]
    public async Task ApiKey_store_agrees_with_the_model()
        => await new ApiKeyStateMachine().CheckAsync(await CreateStoresAsync(), Iterations);

    /// <summary>Checks the idempotency store against the model.</summary>
    /// <returns>The completion task.</returns>
    [Fact]
    public async Task Idempotency_store_agrees_with_the_model()
        => await new IdempotencyStateMachine().CheckAsync(await CreateStoresAsync(), Iterations);

    /// <summary>Checks the job store against the model, with a clock the sequence moves.</summary>
    /// <returns>The completion task.</returns>
    [Fact]
    public async Task Job_store_agrees_with_the_model()
        => await new JobStateMachine().CheckAsync(await CreateStoresAsync(), Iterations);

    /// <summary>
    /// Replays a lease asked about at the very instant it ends, which a generated sequence draws rarely: the job is still
    /// the first worker's, and it is free one second after.
    /// </summary>
    /// <returns>The completion task.</returns>
    [Fact]
    public async Task Job_store_holds_a_lease_until_the_instant_it_ends()
        => await new JobStateMachine().ReplayAsync(JobDirectedPlans.LeaseHeldUntilItEnds, await CreateStoresAsync());

    /// <summary>
    /// Replays a tenant ceiling counted at the instant a lease ends: the lease still counts at that instant, and it does
    /// not one second after.
    /// </summary>
    /// <returns>The completion task.</returns>
    [Fact]
    public async Task Job_store_counts_a_live_lease_against_a_tenant_ceiling_until_the_instant_it_ends()
        => await new JobStateMachine().ReplayAsync(JobDirectedPlans.LiveLeaseCountsUntilItEnds, await CreateStoresAsync());

    /// <summary>Replays the cancel of a leased job and of a running one and reads each back: no worker, no end of a lease.</summary>
    /// <returns>The completion task.</returns>
    [Fact]
    public async Task Job_store_shows_a_cancelled_job_without_a_lease()
        => await new JobStateMachine().ReplayAsync(JobDirectedPlans.CancelledJobHoldsNoLease, await CreateStoresAsync());

    /// <summary>
    /// Runs leases, fenced writes, cancellations and item reports at the same time and checks that some serial order of
    /// the model explains every result: one worker wins a job, a write with a lease that was replaced loses.
    /// </summary>
    /// <returns>The completion task.</returns>
    [Fact]
    public async Task Job_store_races_have_a_serial_explanation()
        => await new JobStateMachine().CheckConcurrentAsync(await CreateStoresAsync(), Iterations, RaceRepeats);

    /// <summary>Checks the quota store against the model.</summary>
    /// <returns>The completion task.</returns>
    [Fact]
    public async Task Quota_store_agrees_with_the_model()
        => await new QuotaStateMachine().CheckAsync(await CreateStoresAsync(), Iterations);

    /// <summary>
    /// Runs counter increments, threshold claims, rule saves and reads at the same time and checks that some serial
    /// order of the model explains every result: no increment is lost and a threshold is claimed once.
    /// </summary>
    /// <returns>The completion task.</returns>
    [Fact]
    public async Task Quota_store_races_have_a_serial_explanation()
        => await new QuotaStateMachine().CheckConcurrentAsync(await CreateStoresAsync(), Iterations, RaceRepeats);

    /// <summary>Checks the webhook store against the model.</summary>
    /// <returns>The completion task.</returns>
    [Fact]
    public async Task Webhook_store_agrees_with_the_model()
        => await new WebhookStateMachine().CheckAsync(await CreateStoresAsync(), Iterations);

    /// <summary>
    /// Runs saves, deletes, outcome records and reads of subscriptions at the same time and checks that some serial order
    /// of the model explains every result: the failure counter loses no failure and one call disables a subscription.
    /// </summary>
    /// <returns>The completion task.</returns>
    [Fact]
    public async Task Webhook_store_races_have_a_serial_explanation()
        => await new WebhookStateMachine().CheckConcurrentAsync(await CreateStoresAsync(), Iterations, RaceRepeats);

    /// <summary>Checks the session store against the model.</summary>
    /// <returns>The completion task.</returns>
    [Fact]
    public async Task Session_store_agrees_with_the_model()
        => await new SessionStateMachine().CheckAsync(await CreateStoresAsync(), Iterations);
}
