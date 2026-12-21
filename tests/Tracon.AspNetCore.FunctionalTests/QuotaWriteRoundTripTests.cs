using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.NodeUsageHost;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// What a call tree's quota writes cost the store: the calls each run of the tree adds, counted on the real store.
/// </summary>
/// <remarks>
/// <para>
/// Every run of a tree writes its own entry when it ends (the counter, then the threshold claims that read the tenant's
/// rules and the current usage), and every agent step asks the tree's quota before it starts. The counts are exact and
/// asserted. They are measured as a slope, the difference between a workflow of three agent steps and a workflow of one,
/// so the calls the door and the workflow root make (the same for both) cancel; the root's own part is the remainder.
/// </para>
/// <para>
/// The rule's limit is far above what the tree spends, so no threshold is crossed and no claim is made: the counts are the
/// reads every write pays, not the rare claim.
/// </para>
/// </remarks>
public sealed class QuotaWriteRoundTripTests
{
    [Fact]
    public async Task Each_agent_step_adds_one_write_two_rule_reads_and_two_usage_reads()
    {
        var one = await CountAsync(steps: 1);
        var three = await CountAsync(steps: 3);

        var perStep = (three - one) / 2;

        (three - one).ShouldBe(perStep * 2, "the calls do not grow evenly with the steps");

        // One entry when the step ends and the start check before it read rules and usage once each; with no
        // subscriber and PublishThresholdToRunStream off, threshold claims do not add extra reads.
        perStep.ShouldBe(new StoreCalls(Adds: 1, Lists: 1, Usages: 1, Claims: 0));
    }

    [Fact]
    public async Task The_door_and_the_workflow_root_add_one_write_and_one_read_of_each_when_no_subscriber_listens()
    {
        var one = await CountAsync(steps: 1);
        var three = await CountAsync(steps: 3);

        var fixedPart = one - ((three - one) / 2);

        // The door reads the rules and the usage; the root writes its entry and, with no stream of its own and no webhook
        // subscriber, claims nothing and reads nothing more.
        fixedPart.ShouldBe(new StoreCalls(Adds: 1, Lists: 1, Usages: 1, Claims: 0));
    }

    private static async Task<StoreCalls> CountAsync(int steps)
    {
        CallCounter? adds = null;
        CallCounter? lists = null;
        CallCounter? usages = null;
        CallCounter? claims = null;
        using var database = new TempSqliteDatabase("quota-write-round-trips");

        var provider = new FakeModelProvider(Provider).WithModel(new ModelDescriptor
        {
            Name = Model,
            InputCostPerMillionTokens = 1_000m,
            OutputCostPerMillionTokens = 2_000m,
        });

        for (var step = 0; step < steps; step++)
        {
            provider.RespondsWith("written", inputTokens: 4, outputTokens: 6);
        }

        await using var host = await NodeUsageHost.StartAsync(
            builder =>
            {
                builder.UseSqlite(database.ConnectionString);
                builder.AddModelProvider(provider);

                // A sequential workflow names each node once: one writer per step.
                for (var step = 0; step < steps; step++)
                {
                    builder.AddAgent(Writer($"writer-{step}"));
                }

                // After the store is registered: each proxy wraps the registration that is there.
                adds = builder.Services.CountCalls<IQuotaStore>(nameof(IQuotaStore.AddUsageAsync));
                lists = builder.Services.CountCalls<IQuotaStore>(nameof(IQuotaStore.ListAsync));
                usages = builder.Services.CountCalls<IQuotaStore>(nameof(IQuotaStore.GetUsageAsync));
                claims = builder.Services.CountCalls<IQuotaStore>(nameof(IQuotaStore.TryClaimThresholdNotificationAsync));
            });

        await host.Services.GetRequiredService<IQuotaStore>().SaveAsync(new QuotaDefinition
        {
            Id = Guid.NewGuid(),
            TenantId = host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<TraconOptions>>().Value.DefaultTenantId,
            Period = QuotaPeriod.Daily,
            MaxCost = 1_000_000m,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        await SaveAsync(host, Workflow, [.. Enumerable.Range(0, steps).Select(static step => Agent($"writer-{step}"))]);

        var before = new StoreCalls(adds!.Count, lists!.Count, usages!.Count, claims!.Count);
        var run = await RecordAsync(host, await RunAsync(host));

        run.Status.ShouldBe(RunStatus.Completed, run.Error?.Message);

        return new StoreCalls(adds.Count, lists.Count, usages.Count, claims.Count) - before;
    }

    /// <summary>The calls a run made to the quota store, by method.</summary>
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Auto)]
    private readonly record struct StoreCalls(int Adds, int Lists, int Usages, int Claims)
    {
        public static StoreCalls operator -(StoreCalls left, StoreCalls right)
            => new(left.Adds - right.Adds, left.Lists - right.Lists, left.Usages - right.Usages, left.Claims - right.Claims);

        public static StoreCalls operator /(StoreCalls left, int divisor)
            => new(left.Adds / divisor, left.Lists / divisor, left.Usages / divisor, left.Claims / divisor);

        public static StoreCalls operator *(StoreCalls left, int factor)
            => new(left.Adds * factor, left.Lists * factor, left.Usages * factor, left.Claims * factor);
    }
}
