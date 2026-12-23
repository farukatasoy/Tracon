using Shouldly;
using Xunit;

namespace Tracon.Testing.Contracts.Storage;

// The culture a run was requested with: written once, kept by a later write, and read back on every path.
public abstract partial class RunStoreContract
{
    [Fact]
    public async Task A_run_keeps_its_requested_culture()
    {
        AmbientTenant.TenantId = TenantA;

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

        // The orphan claim reads through its own column list; the continuation the reconciler queues copies this value.
        var orphan = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(orphan) with { StartedAt = DateTimeOffset.UtcNow.AddMinutes(-10), Culture = "tr" });

        await LetTheMarkAgeAsync();

        var claimed = await Store.ClaimOrphanedRunsAsync(staleAfter: OrphanThreshold, max: 10);

        claimed.Single(record => record.Id == orphan).Culture.ShouldBe("tr");
    }
}
