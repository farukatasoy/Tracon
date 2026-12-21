namespace Tracon.Testing.Contracts.Storage;

/// <summary>
/// Behavior tests for the <see cref="IRunInjectionStore"/> contract.
/// </summary>
public abstract class RunInjectionStoreContract : StoreCancellationContract<IRunInjectionStore>
{
    private const string TenantA = "tenant-injection-a";
    private const string TenantB = "tenant-injection-b";
    private readonly Guid _cancelRunId = Guid.NewGuid();

    /// <summary>Prepares a parent run row when the backing store enforces a foreign key to runs.</summary>
    /// <param name="runId">The run identifier.</param>
    /// <param name="tenantId">The owning tenant identifier.</param>
    protected virtual ValueTask PrepareRunAsync(Guid runId, string tenantId) => ValueTask.CompletedTask;

    /// <inheritdoc />
    protected override ValueTask CancellableReadAsync(CancellationToken cancellationToken)
        => new(Store.ListAsync(TenantA, _cancelRunId, cancellationToken).AsTask());

    /// <inheritdoc />
    protected override async ValueTask CancellableWriteAsync(CancellationToken cancellationToken)
    {
        await PrepareRunAsync(_cancelRunId, TenantA);
        await Store.EnqueueAsync(
            new RunInjection
            {
                Id = Guid.NewGuid(),
                RunId = _cancelRunId,
                TenantId = TenantA,
                Text = "ping",
                CreatedAt = DateTimeOffset.UtcNow,
            },
            cancellationToken);
    }

    /// <inheritdoc />
    protected override async ValueTask<bool> WroteAnythingAsync()
        => (await Store.ListAsync(TenantA, _cancelRunId)).Count > 0;

    /// <summary>Enqueued messages round-trip in acceptance order and transition to delivered on claim.</summary>
    [Fact]
    public async Task Enqueued_messages_round_trip_and_claim_marks_them_delivered()
    {
        var runId = Guid.NewGuid();
        await PrepareRunAsync(runId, TenantA);

        var t0 = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);
        var first = NewInjection(runId, TenantA, "first", t0);
        var second = NewInjection(runId, TenantA, "second", t0.AddSeconds(1));

        (await Store.EnqueueAsync(second)).ShouldBeTrue();
        (await Store.EnqueueAsync(first)).ShouldBeTrue();

        var beforeClaim = await Store.ListAsync(TenantA, runId);
        beforeClaim.Select(static r => r.Id).ShouldBe([first.Id, second.Id]);
        beforeClaim.ShouldAllBe(static r => r.DeliveredAt == null);

        var claimAt = t0.AddSeconds(5);
        var claimed = await Store.ClaimPendingAsync(TenantA, [runId], claimAt);
        claimed.Select(static r => r.Id).ShouldBe([first.Id, second.Id]);
        claimed.ShouldAllBe(r => r.DeliveredAt == claimAt);

        var claimedAgain = await Store.ClaimPendingAsync(TenantA, [runId], claimAt.AddSeconds(1));
        claimedAgain.ShouldBeEmpty();

        var afterClaim = await Store.ListAsync(TenantA, runId);
        afterClaim.ShouldAllBe(r => r.DeliveredAt == claimAt);
    }

    /// <summary>A run rejects pending injections beyond <see cref="RunInjection.MaxPendingPerRun"/> until drained.</summary>
    [Fact]
    public async Task Enqueue_stops_at_max_pending_per_run_and_resumes_after_claim()
    {
        var runId = Guid.NewGuid();
        await PrepareRunAsync(runId, TenantA);
        var t0 = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);

        for (var i = 0; i < RunInjection.MaxPendingPerRun; i++)
        {
            (await Store.EnqueueAsync(NewInjection(runId, TenantA, $"msg-{i}", t0.AddSeconds(i)))).ShouldBeTrue();
        }

        (await Store.EnqueueAsync(NewInjection(runId, TenantA, "overflow", t0.AddMinutes(1)))).ShouldBeFalse();

        await Store.ClaimPendingAsync(TenantA, [runId], t0.AddMinutes(2));

        (await Store.EnqueueAsync(NewInjection(runId, TenantA, "after-drain", t0.AddMinutes(3)))).ShouldBeTrue();
    }

    /// <summary>Another tenant cannot list or claim a run's injections.</summary>
    [Fact]
    public async Task Another_tenant_cannot_list_or_claim_injections()
    {
        var runId = Guid.NewGuid();
        await PrepareRunAsync(runId, TenantA);
        var injection = NewInjection(runId, TenantA, "secret-tenant-a", DateTimeOffset.UtcNow);

        (await Store.EnqueueAsync(injection)).ShouldBeTrue();
        (await Store.ListAsync(TenantB, runId)).ShouldBeEmpty();
        (await Store.ClaimPendingAsync(TenantB, [runId], DateTimeOffset.UtcNow)).ShouldBeEmpty();
        (await Store.ListAsync(TenantA, runId)).ShouldHaveSingleItem().DeliveredAt.ShouldBeNull();
    }

    /// <summary>Two concurrent claims never receive the same row.</summary>
    [Fact]
    public async Task Concurrent_claims_deliver_each_row_at_most_once()
    {
        var runId = Guid.NewGuid();
        await PrepareRunAsync(runId, TenantA);
        var t0 = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);

        for (var i = 0; i < 6; i++)
        {
            (await Store.EnqueueAsync(NewInjection(runId, TenantA, $"c-{i}", t0.AddMilliseconds(i)))).ShouldBeTrue();
        }

        var results = await Task.WhenAll(
            Store.ClaimPendingAsync(TenantA, [runId], t0.AddSeconds(1)).AsTask(),
            Store.ClaimPendingAsync(TenantA, [runId], t0.AddSeconds(2)).AsTask());

        var allClaimed = results.SelectMany(static r => r).ToList();
        allClaimed.Count.ShouldBe(6);
        allClaimed.Select(static r => r.Id).Distinct().Count().ShouldBe(6);
    }

    /// <summary>Claiming across multiple run identifiers claims pending rows from all of them in acceptance order.</summary>
    [Fact]
    public async Task Claiming_multiple_run_ids_returns_all_pending_in_order()
    {
        var sourceRunId = Guid.NewGuid();
        var continuationRunId = Guid.NewGuid();
        await PrepareRunAsync(sourceRunId, TenantA);
        await PrepareRunAsync(continuationRunId, TenantA);
        var t0 = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);

        var fromSource = NewInjection(sourceRunId, TenantA, "from-source", t0);
        var fromContinuation = NewInjection(continuationRunId, TenantA, "from-continuation", t0.AddSeconds(1));

        (await Store.EnqueueAsync(fromSource)).ShouldBeTrue();
        (await Store.EnqueueAsync(fromContinuation)).ShouldBeTrue();

        var claimed = await Store.ClaimPendingAsync(TenantA, [continuationRunId, sourceRunId], t0.AddSeconds(2));
        claimed.Select(static r => r.Id).ShouldBe([fromSource.Id, fromContinuation.Id]);
    }

    private static RunInjection NewInjection(Guid runId, string tenantId, string text, DateTimeOffset createdAt)
        => new()
        {
            Id = Guid.NewGuid(),
            RunId = runId,
            TenantId = tenantId,
            Text = text,
            UserId = "operator-1",
            CreatedAt = createdAt,
        };
}
