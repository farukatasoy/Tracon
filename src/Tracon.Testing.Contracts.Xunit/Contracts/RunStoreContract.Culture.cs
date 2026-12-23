using Shouldly;
using Xunit;

namespace Tracon.Testing.Contracts.Storage;

// The culture a run was requested with: written once, kept by a later write, and read back on every path.
public abstract partial class RunStoreContract
{
    [Fact]
    public async Task Culture_round_trips_and_is_null_when_none_was_requested()
    {
        var withCulture = TraconId.NewId();
        var without = TraconId.NewId();

        var started = await Store.StartRunAsync(TestData.Run(withCulture) with { Culture = "tr-TR" });
        await Store.StartRunAsync(TestData.Run(without));

        started.Culture.ShouldBe("tr-TR", "the requested text is stored, not the instruction entry it selects");
        (await Store.GetRunAsync(withCulture)).ShouldNotBeNull().Culture.ShouldBe("tr-TR");
        (await Store.GetRunAsync(without)).ShouldNotBeNull().Culture.ShouldBeNull();

        var listed = await Store.QueryRunsAsync(new RunQuery { OnlyRootRuns = false });

        listed.Single(record => record.Id == withCulture).Culture.ShouldBe("tr-TR");
        listed.Single(record => record.Id == without).Culture.ShouldBeNull();
    }

    [Fact]
    public async Task A_second_write_without_a_culture_keeps_the_queued_rows_culture()
    {
        // The queued row holds what the caller asked for; the write that starts the run may not know it.
        var promoted = TraconId.NewId();
        var restarted = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(promoted) with { Status = RunStatus.Queued, Culture = "tr" });
        await Store.StartRunAsync(TestData.Run(restarted) with { Status = RunStatus.Queued, Culture = "tr" });

        (await Store.PromoteQueuedRunAsync(TestData.Run(promoted))).ShouldBeTrue();
        var second = await Store.StartRunAsync(TestData.Run(restarted));

        second.Culture.ShouldBe("tr", "the return value says what the row holds");
        (await Store.GetRunAsync(promoted)).ShouldNotBeNull().Culture.ShouldBe("tr");
        (await Store.GetRunAsync(restarted)).ShouldNotBeNull().Culture.ShouldBe("tr");
    }

    [Fact]
    public async Task ClaimOrphanedRunsAsync_reports_the_culture_on_the_claimed_record()
    {
        // The claim reads through its own column list; the continuation the reconciler queues copies this value.
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(runId) with { StartedAt = DateTimeOffset.UtcNow.AddMinutes(-10), Culture = "tr" });

        await LetTheMarkAgeAsync();

        var claimed = await Store.ClaimOrphanedRunsAsync(staleAfter: OrphanThreshold, max: 10);

        claimed.Single(record => record.Id == runId).Culture.ShouldBe("tr");
    }
}
