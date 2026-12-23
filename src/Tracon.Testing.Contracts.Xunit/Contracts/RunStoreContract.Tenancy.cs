using Tracon.Testing.Contracts.Internal;

namespace Tracon.Testing.Contracts.Storage;

// The scenarios for the expected and canonical tenant of a write, stored NUL text,
// paging over runs that started together, and concurrent starts of one run.
public abstract partial class RunStoreContract
{
    [Fact]
    public async Task Summary_and_time_series_do_not_leak_across_tenants()
    {
        var now = DateTimeOffset.UtcNow;
        var from = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, TimeSpan.Zero).AddHours(-1);

        AmbientTenant.TenantId = TenantA;
        var experimentId = Guid.NewGuid();
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId) with
        {
            StartedAt = from.AddMinutes(5),
            ExperimentId = experimentId,
            Variant = "control",
        });

        AmbientTenant.TenantId = TenantB;

        (await Store.GetStatisticsAsync(new RunStatisticsQuery())).TotalRuns.ShouldBe(0);
        (await Store.GetTimeSeriesAsync(new RunTimeSeriesQuery
        {
            From = from,
            To = from.AddHours(1),
            Bucket = TimeSeriesBucket.Hour,
        })).Sum(static point => point.Runs).ShouldBe(0);
        (await Store.GetExperimentResultsAsync(new ExperimentResultsQuery { ExperimentId = experimentId })).ShouldBeEmpty();

        AmbientTenant.TenantId = TenantA;

        (await Store.GetStatisticsAsync(new RunStatisticsQuery())).TotalRuns.ShouldBe(1);
        (await Store.GetTimeSeriesAsync(new RunTimeSeriesQuery
        {
            From = from,
            To = from.AddHours(1),
            Bucket = TimeSeriesBucket.Hour,
        })).Sum(static point => point.Runs).ShouldBe(1);
        (await Store.GetExperimentResultsAsync(new ExperimentResultsQuery { ExperimentId = experimentId })).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Error_class_filter_does_not_return_another_tenants_runs()
    {
        // Each tenant holds one run of the asked class and one of another, so a filter that reads the wrong tenant or
        // no class at all answers with more than one row.
        var owners = new Dictionary<string, Guid>(StringComparer.Ordinal);

        foreach (var tenant in (string[])[TenantA, TenantB])
        {
            AmbientTenant.TenantId = tenant;

            foreach (var errorClass in (RunErrorClass[])[RunErrorClass.ProviderError, RunErrorClass.RateLimited])
            {
                var runId = TraconId.NewId();
                await Store.StartRunAsync(TestData.Run(runId));
                await Store.CompleteRunAsync(new RunCompletion
                {
                    RunId = runId,
                    Status = RunStatus.Failed,
                    CompletedAt = DateTimeOffset.UtcNow,
                    Error = new RunError { Type = "upstream_error", Message = "boom", Class = errorClass },
                });

                if (errorClass == RunErrorClass.ProviderError)
                {
                    owners.Add(tenant, runId);
                }
            }
        }

        foreach (var (tenant, runId) in owners)
        {
            AmbientTenant.TenantId = tenant;

            (await Store.QueryRunsAsync(new RunQuery { ErrorClass = RunErrorClass.ProviderError }))
                .ShouldHaveSingleItem()
                .Id.ShouldBe(runId);
        }
    }

    [Fact]
    public async Task Run_record_is_stamped_with_the_current_tenant()
    {
        // Moved from IsolationTests.cs: now runs across all four
        // test runs, not just PostgreSQL.
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        var record = await Store.StartRunAsync(TestData.Run(runId));

        record.TenantId.ShouldBe(TenantA);
        (await Store.GetRunAsync(runId))!.TenantId.ShouldBe(TenantA);
    }

    // --- EXPECTED tenant on sub-write paths ---
    //
    // 🚨 These four tests close a defect. From until 2026-08-08,
    // AppendEventAsync / CompleteRunAsync / UpdateRunCostAsync /
    // RecordToolInvocationAsync carried NO tenant filter at all. Filtering by
    // the ambient tenant was tried and REVERTED: RunStartInfo.TenantId
    // deliberately overrides the ambient tenant (this is how workflows and
    // the job queue operate), and the filter was dropping legitimate writes.
    // The fix is not the ambient tenant but the EXPECTED tenant carried by
    // the call.
    //
    // Each test is two-directional: the wrong tenant is rejected, the CORRECT
    // tenant succeeds. A one-directional check would also pass a broken
    // condition that rejects every write.

    [Fact]
    public async Task AppendEventAsync_does_not_write_with_the_wrong_expected_tenant()
    {
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        await Should.ThrowAsync<TraconException>(async () =>
            await Store.AppendEventAsync(TestData.Event(runId, 0) with { TenantId = TenantB }));

        // The correct tenant succeeds; the condition is not too narrow.
        await Store.AppendEventAsync(TestData.Event(runId, 0) with { TenantId = TenantA });

        var events = new List<RunEvent>();

        await foreach (var runEvent in Store.ReadEventsAsync(runId))
        {
            events.Add(runEvent);
        }

        events.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task CompleteRunAsync_does_not_close_with_the_wrong_expected_tenant()
    {
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        await Should.ThrowAsync<TraconException>(async () => await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            TenantId = TenantB,
        }));

        (await Store.GetRunAsync(runId))!.Status.ShouldBe(RunStatus.Running);

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            TenantId = TenantA,
        });

        (await Store.GetRunAsync(runId))!.Status.ShouldBe(RunStatus.Completed);
    }

    [Fact]
    public async Task UpdateRunCostAsync_does_not_update_with_the_wrong_expected_tenant()
    {
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        var cost = new RunCost
        {
            InputCost = 1.5m,
            OutputCost = 2.5m,
            Currency = "USD",
            Source = PricingSource.Catalog,
        };

        // This is a maintenance path: it is SILENTLY skipped for the wrong
        // tenant, no exception is thrown.
        await Store.UpdateRunCostAsync(runId, cost, TenantB);
        (await Store.GetRunAsync(runId))!.Cost.ShouldBeNull();

        await Store.UpdateRunCostAsync(runId, cost, TenantA);
        (await Store.GetRunAsync(runId))!.Cost!.InputCost.ShouldBe(1.5m);
    }

    [Fact]
    public async Task RecordToolInvocationAsync_does_not_write_with_the_wrong_expected_tenant()
    {
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        var invocation = new ToolInvocationRecord
        {
            Id = TraconId.NewId(),
            RunId = runId,
            ToolName = "get_order",
            CreatedAt = DateTimeOffset.UtcNow,
        };

        await Should.ThrowAsync<TraconException>(async () =>
            await Store.RecordToolInvocationAsync(invocation with { TenantId = TenantB }));

        (await Store.ListToolInvocationsAsync(runId)).ShouldBeEmpty();

        await Store.RecordToolInvocationAsync(invocation with { TenantId = TenantA });

        (await Store.ListToolInvocationsAsync(runId)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Records_written_with_an_expected_tenant_read_back_without_it()
    {
        // The expected tenant is the WHERE guard of a write and is not stored. A store that keeps the object it was
        // given returns the writer's spelling of it ("Tenant-A"), and a store that keeps columns returns nothing:
        // the same record would read differently depending on the store. The documented read is null.
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        await Store.AppendEventAsync(TestData.Event(runId, 0) with { TenantId = TenantA });
        await Store.AppendEventsAsync(
            [TestData.Event(runId, 1) with { TenantId = TenantA }, TestData.Event(runId, 2) with { TenantId = TenantA }]);
        await Store.RecordToolInvocationAsync(new ToolInvocationRecord
        {
            Id = TraconId.NewId(),
            RunId = runId,
            ToolName = "get_order",
            CreatedAt = DateTimeOffset.UtcNow,
            TenantId = TenantA,
        });
        await Store.RecordNonTokenUsageAsync(new NonTokenUsageRecord
        {
            Id = TraconId.NewId(),
            RunId = runId,
            NodeName = "speak",
            CreatedAt = DateTimeOffset.UtcNow,
            Usage = new ToolCallUsage { Unit = ToolUsageUnits.Characters, Quantity = 10m, Cost = 0.01m, Currency = "USD" },
            TenantId = TenantA,
        });

        var events = await ReadEventsOfAsync(runId);

        events.Count.ShouldBe(3);
        events.ShouldAllBe(runEvent => runEvent.TenantId == null);
        (await Store.ListToolInvocationsAsync(runId)).ShouldHaveSingleItem().TenantId.ShouldBeNull();
        (await Store.ListNonTokenUsageAsync(runId)).ShouldHaveSingleItem().TenantId.ShouldBeNull();
    }

    // --- Orphaned run reconciliation ---

    [Fact]
    public async Task TouchHeartbeatAsync_silently_skips_a_nonexistent_or_non_Running_id()
    {
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));
        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
        });

        // Neither a nonexistent id nor a Completed row should throw -- this is
        // a maintenance signal, it must not interrupt the run.
        await Store.TouchHeartbeatAsync([runId, TraconId.NewId()]);

        (await Store.GetRunAsync(runId))!.Status.ShouldBe(RunStatus.Completed);
    }

    /// <summary>
    /// A NUL character in an event's text does not fail the write.
    /// </summary>
    /// <remarks>
    /// PostgreSQL cannot hold U+0000 in a <c>text</c> value, and a model reply or a tool
    /// result can carry one. A store may keep it or write U+FFFD in its place; it must not
    /// refuse the event and lose it.
    /// </remarks>
    [Fact]
    public async Task An_event_whose_text_holds_a_NUL_character_is_stored()
    {
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        await Store.AppendEventAsync(TestData.Event(runId, 0) with { Text = "before\0after" });

        await foreach (var runEvent in Store.ReadEventsAsync(runId))
        {
            runEvent.Text.ShouldBeOneOf("before\0after", "before\uFFFDafter");
        }

        (await Store.GetLastEventSequenceAsync(runId)).ShouldBe(0);
    }

    /// <summary>
    /// Pages over runs that started at the same instant list every run once, in the same order each time.
    /// </summary>
    /// <remarks>
    /// A page is a skip and a take over a sorted list. When the sort key is the start time alone, runs that share
    /// one have no fixed order: the database may hand them back differently on two reads, so a run lands on two
    /// pages or on none. A batch of runs started in one tick shares a timestamp, so this is the common case, not an
    /// edge.
    /// </remarks>
    [Fact]
    public async Task Paging_through_runs_that_started_at_the_same_instant_lists_each_run_once()
    {
        var agent = $"paging-{TraconId.NewId():N}";
        var startedAt = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        var expected = new List<Guid>();

        for (var i = 0; i < 17; i++)
        {
            var runId = TraconId.NewId();
            expected.Add(runId);
            await Store.StartRunAsync(TestData.Run(runId, agent) with { StartedAt = startedAt });
        }

        async Task<List<Guid>> PageThroughAsync()
        {
            var seen = new List<Guid>();

            for (var skip = 0; skip < expected.Count + 6; skip += 4)
            {
                var page = await Store.QueryRunsAsync(new RunQuery { AgentName = agent, Skip = skip, Take = 4 });
                seen.AddRange(page.Select(static run => run.Id));
            }

            return seen;
        }

        var first = await PageThroughAsync();
        var second = await PageThroughAsync();

        first.Count.ShouldBe(expected.Count, "a run was listed twice or not at all");
        first.ShouldBe(expected, ignoreOrder: true);
        second.ShouldBe(first, "the same pages in a different order on the second read");
    }

    /// <summary>
    /// Writers that start one run at the same time each leave what they know: the user one gave and the labels another
    /// gave are both on the run, whichever of them wrote last.
    /// </summary>
    /// <remarks>
    /// A run that is started twice (queued, then running) keeps the attribution the first write got right. A store that
    /// reads the run, merges and writes it back lets two writers that read the same record each write a copy that is
    /// missing what the other knew.
    /// </remarks>
    [Fact]
    public async Task Writers_that_start_one_run_at_the_same_time_each_leave_what_they_know()
    {
        var token = TestContext.Current.CancellationToken;
        const int Writers = 8;
        const int Rounds = 60;

        AmbientTenant.TenantId = TenantA;

        for (var round = 0; round < Rounds; round++)
        {
            var id = TraconId.NewId();

            await Store.StartRunAsync(TestData.Run(id) with { Status = RunStatus.Queued, UserId = null, Labels = null }, token);

            // Dedicated threads that start the call together: tasks on the pool run one after the other on a busy
            // machine, and the window two overlapping writers need is a few instructions wide.
            var starts = Enumerable.Range(0, Writers).Select(index => TestData.Run(id) with
            {
                UserId = index % 2 == 0 ? "alice" : null,
                Labels = index % 2 == 1 ? new Dictionary<string, string>(StringComparer.Ordinal) { ["team"] = "payments" } : null,
            }).ToArray();

            SimultaneousCalls.Run(
                Writers,
                index => Store.StartRunAsync(starts[index], token).AsTask().GetAwaiter().GetResult());

            var run = (await Store.GetRunAsync(id, token)).ShouldNotBeNull();

            run.UserId.ShouldBe("alice", $"round {round}: the user one writer gave was lost");
            run.Labels.ShouldNotBeNull($"round {round}: the labels one writer gave were lost")["team"].ShouldBe("payments");
        }
    }

    /// <summary>
    /// A run's tenant is stored in its canonical form, whichever spelling started it, and the record reads
    /// back with that form.
    /// </summary>
    /// <remarks>
    /// The run endpoints compare a run's <c>TenantId</c> with the request's tenant as ordinal text. A store
    /// that hands back the spelling it was given makes a request for the caller's own run look like a request
    /// for another tenant's.
    /// </remarks>
    [Fact]
    public async Task A_run_started_under_another_letter_case_is_read_back_with_the_canonical_tenant()
    {
        var token = TestContext.Current.CancellationToken;

        // The tenant comes from the ambient context.
        AmbientTenant.TenantId = "Tenant-A";
        var ambient = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(ambient), token);

        // The start info names its own tenant, which wins over the ambient one.
        AmbientTenant.TenantId = TenantA;
        var explicitTenant = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(explicitTenant) with { TenantId = "TENANT-A" }, token);

        (await Store.GetRunAsync(ambient, token)).ShouldNotBeNull().TenantId.ShouldBe("tenant-a");
        (await Store.GetRunAsync(explicitTenant, token)).ShouldNotBeNull().TenantId.ShouldBe("tenant-a");
    }
}
