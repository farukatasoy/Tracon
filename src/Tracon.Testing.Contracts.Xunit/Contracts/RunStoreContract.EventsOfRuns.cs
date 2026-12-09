using Tracon.Testing.Contracts.Internal;

namespace Tracon.Testing.Contracts.Storage;

// The scenarios for reading the events of several runs in one call.
public abstract partial class RunStoreContract
{
    [Fact]
    public async Task ReadEventsOfRunsAsync_returns_the_ambient_tenants_runs_in_the_order_named_and_each_run_in_sequence_order()
    {
        AmbientTenant.TenantId = TenantA;
        var first = await StartWithEventsAsync(3);
        var second = await StartWithEventsAsync(2);

        AmbientTenant.TenantId = TenantB;
        var other = await StartWithEventsAsync(2);

        AmbientTenant.TenantId = TenantA;
        var missing = TraconId.NewId();

        var events = await Store.ReadEventsOfRunsAsync(new RunEventsQuery { RunIds = [second, other, missing, first, second] });

        events.Select(static runEvent => (runEvent.RunId, runEvent.Sequence)).ShouldBe(
        [
            (second, 0L), (second, 1L),
            (first, 0L), (first, 1L), (first, 2L),
        ]);

        AmbientTenant.TenantId = TenantB;

        (await Store.ReadEventsOfRunsAsync(new RunEventsQuery { RunIds = [first, second, other] }))
            .Select(static runEvent => runEvent.RunId).Distinct().ShouldBe([other], "another tenant's runs read as runs that do not exist");
    }

    [Fact]
    public async Task ReadEventsOfRunsAsync_reads_only_the_named_types_and_custom_types()
    {
        var first = await StartWithEventsAsync(2, "contoso.summary");
        var second = await StartWithEventsAsync(1, "contoso.other");

        var customs = await Store.ReadEventsOfRunsAsync(new RunEventsQuery { RunIds = [first, second], Types = [RunEventType.Custom] });

        customs.Select(static runEvent => (runEvent.RunId, runEvent.CustomType)).ShouldBe(
            [(first, "contoso.summary"), (second, "contoso.other")]);

        var summaries = await Store.ReadEventsOfRunsAsync(new RunEventsQuery { RunIds = [first, second], CustomTypes = ["contoso.summary"] });

        var summary = summaries.ShouldHaveSingleItem();
        summary.RunId.ShouldBe(first);
        summary.Type.ShouldBe(RunEventType.Custom);
        summary.Payload.ShouldBe("""{"summary":true}""");

        var deltas = await Store.ReadEventsOfRunsAsync(new RunEventsQuery { RunIds = [first, second], Types = [RunEventType.MessageDelta] });

        deltas.Select(static runEvent => (runEvent.RunId, runEvent.Text)).ShouldBe(
            [(first, "chunk-0"), (first, "chunk-1"), (second, "chunk-0")]);

        (await Store.ReadEventsOfRunsAsync(new RunEventsQuery
        {
            RunIds = [first, second],
            Types = [RunEventType.MessageDelta],
            CustomTypes = ["contoso.summary"],
        })).ShouldBeEmpty("the two filters both apply");
    }

    [Fact]
    public async Task ReadEventsOfRunsAsync_reads_nothing_for_no_runs_and_a_run_without_events()
    {
        var empty = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(empty));

        (await Store.ReadEventsOfRunsAsync(new RunEventsQuery { RunIds = [] })).ShouldBeEmpty();
        (await Store.ReadEventsOfRunsAsync(new RunEventsQuery { RunIds = [empty] })).ShouldBeEmpty();
    }

    [Fact]
    public async Task ReadEventsOfRunsAsync_reads_as_many_runs_as_a_query_may_name()
    {
        var runIds = new List<Guid>(RunEventsQuery.MaxRunIds);

        for (var index = 0; index < RunEventsQuery.MaxRunIds; index++)
        {
            var runId = TraconId.NewId();
            await Store.StartRunAsync(TestData.Run(runId));
            await Store.AppendEventAsync(new RunEvent
            {
                RunId = runId,
                Sequence = 0,
                Type = RunEventType.MessageDelta,
                Timestamp = DateTimeOffset.UtcNow,
                Text = "only",
            });
            runIds.Add(runId);
        }

        var events = await Store.ReadEventsOfRunsAsync(new RunEventsQuery { RunIds = runIds });

        events.Select(static runEvent => runEvent.RunId).ShouldBe(runIds);
    }

    /// <summary>
    /// Starts a run in the ambient tenant with <paramref name="deltas"/> text chunks, then, when <paramref name="customType"/>
    /// is given, one custom event of that type.
    /// </summary>
    private async Task<Guid> StartWithEventsAsync(int deltas, string? customType = null)
    {
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        var events = new List<RunEvent>();
        var at = DateTimeOffset.UtcNow;

        for (var index = 0; index < deltas; index++)
        {
            events.Add(new RunEvent
            {
                RunId = runId,
                Sequence = index,
                Type = RunEventType.MessageDelta,
                Timestamp = at.AddMilliseconds(index),
                Text = "chunk-" + index,
            });
        }

        if (customType is not null)
        {
            events.Add(new RunEvent
            {
                RunId = runId,
                Sequence = deltas,
                Type = RunEventType.Custom,
                Timestamp = at.AddMilliseconds(deltas),
                CustomType = customType,
                Payload = string.Equals(customType, "contoso.summary", StringComparison.Ordinal) ? """{"summary":true}""" : null,
            });
        }

        // Written one by one, in reverse: the read must order by sequence, not by arrival.
        for (var index = events.Count - 1; index >= 0; index--)
        {
            await Store.AppendEventAsync(events[index]);
        }

        return runId;
    }
}
