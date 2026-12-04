namespace Tracon.Testing.Contracts.Storage;

// The scenarios for heartbeats and for claiming orphaned runs.
public abstract partial class RunStoreContract
{
    // The mark is stamped by the store's own clock and read by the same clock in the claim: a database server's, for a store
    // that shares its database. Only that clock can age it, and the claim that follows is the store's answer, with no
    // question to ask again (it closes what it claims).
    private static async Task LetTheMarkAgeAsync()
        => await Task.Delay(TimeSpan.FromMilliseconds(400)); // delay: product

    [Fact]
    public async Task ClaimOrphanedRunsAsync_marks_a_stale_Running_row_as_Failed()
    {
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        await Store.StartRunAsync(TestData.Run(runId) with { StartedAt = startedAt });

        await LetTheMarkAgeAsync();

        var claimed = await Store.ClaimOrphanedRunsAsync(
            staleAfter: OrphanThreshold,
            max: 10);

        var record = claimed.ShouldHaveSingleItem();
        record.Id.ShouldBe(runId);
        record.Status.ShouldBe(RunStatus.Failed);
        record.Error.ShouldNotBeNull();
        record.Error!.Type.ShouldBe("orphaned");
        record.Error.Class.ShouldBe(RunErrorClass.Infrastructure);

        var stored = await Store.GetRunAsync(runId);
        stored!.Status.ShouldBe(RunStatus.Failed);
        stored.Error!.Type.ShouldBe("orphaned");

        // RunEventWriter no longer exists in that process; reconciliation must
        // write the event itself -- a run that closes without an event cannot
        // answer the "why did it end" question.
        var events = new List<RunEvent>();

        await foreach (var runEvent in Store.ReadEventsAsync(runId))
        {
            events.Add(runEvent);
        }

        events[^1].Type.ShouldBe(RunEventType.RunFailed);
    }

    [Fact]
    public async Task ClaimOrphanedRunsAsync_reports_ContinuedFromRunId_on_the_claimed_record()
    {
        // ClaimOrphanedRunsAsync reads through a SEPARATE column list from
        // GetRunAsync (its own RETURNING/OUTPUT clause, a distinct ordinal
        // position per SQL provider); ContinuedFromRunId_round_trips above
        // only proves the GetRunAsync path. Orphaned-run reconciliation reads
        // THIS field directly off the claimed record to decide whether a
        // continuation chain has already run once (TraconRunContinuationOptions.MaxAttempts).
        AmbientTenant.TenantId = TenantA;

        var sourceRunId = TraconId.NewId();
        var continuationRunId = TraconId.NewId();
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-10);

        await Store.StartRunAsync(TestData.Run(sourceRunId) with { StartedAt = startedAt });
        await Store.StartRunAsync(TestData.Run(continuationRunId) with
        {
            StartedAt = startedAt,
            ContinuedFromRunId = sourceRunId,
        });

        await LetTheMarkAgeAsync();

        var claimed = await Store.ClaimOrphanedRunsAsync(
            staleAfter: OrphanThreshold,
            max: 10);

        claimed.Count.ShouldBe(2);
        claimed.Single(record => record.Id == sourceRunId).ContinuedFromRunId.ShouldBeNull();
        claimed.Single(record => record.Id == continuationRunId).ContinuedFromRunId.ShouldBe(sourceRunId);
    }

    [Fact]
    public async Task ClaimOrphanedRunsAsync_reports_the_kind_and_the_tree_position_on_the_claimed_record()
    {
        // Same reason as the ContinuedFromRunId case above: reconciliation decides
        // from the CLAIMED record whether a run may be continued, and only a root
        // agent run may. A store that dropped Kind or ParentRunId here would
        // send a workflow root or a workflow step into agent continuation.
        AmbientTenant.TenantId = TenantA;

        var workflowRunId = TraconId.NewId();
        var stepRunId = TraconId.NewId();
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-10);

        await Store.StartRunAsync(TestData.Run(workflowRunId, "podcast") with
        {
            StartedAt = startedAt,
            Kind = RunKind.Workflow,
            WorkflowName = "podcast",
        });
        await Store.StartRunAsync(TestData.Run(stepRunId) with
        {
            StartedAt = startedAt,
            ParentRunId = workflowRunId,
            RootRunId = workflowRunId,
            Depth = 1,
        });

        await LetTheMarkAgeAsync();

        var claimed = await Store.ClaimOrphanedRunsAsync(
            staleAfter: OrphanThreshold,
            max: 10);

        var workflow = claimed.Single(record => record.Id == workflowRunId);
        workflow.Kind.ShouldBe(RunKind.Workflow);
        workflow.WorkflowName.ShouldBe("podcast");
        workflow.ParentRunId.ShouldBeNull();
        workflow.Depth.ShouldBe(0);

        var step = claimed.Single(record => record.Id == stepRunId);
        step.Kind.ShouldBe(RunKind.Agent);
        step.ParentRunId.ShouldBe(workflowRunId);
        step.RootRunId.ShouldBe(workflowRunId);
        step.Depth.ShouldBe(1);
    }

    // A threshold outside one millisecond to a little over 68 years (zero or less would call a run that is beating
    // orphaned, and the SQL stores cannot subtract TimeSpan.MinValue) is refused before the cancellation token is looked
    // at and before any run is closed; the two ends of the range are accepted. The run was started with a start time ten
    // minutes back. A store that marks a run when it starts ages the mark on its own clock, and a database clock moves in
    // steps (SQL Server's UTC clock on Linux steps about four milliseconds), so the run is older than one millisecond only
    // once the clock has stepped past the mark: the last claim is asked again until it has, not once.
    [Fact]
    public async Task ClaimOrphanedRunsAsync_takes_only_a_threshold_inside_the_range()
    {
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId) with { StartedAt = DateTimeOffset.UtcNow.AddMinutes(-10) });

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        foreach (var refused in LeaseDurationCases.InvalidDurations)
        {
            await Should.ThrowAsync<ArgumentOutOfRangeException>(
                async () => await Store.ClaimOrphanedRunsAsync(refused, max: 10));

            // The threshold is reported before a cancelled token is.
            await Should.ThrowAsync<ArgumentOutOfRangeException>(
                async () => await Store.ClaimOrphanedRunsAsync(refused, max: 10, cancelled.Token));
        }

        (await Store.GetRunAsync(runId))!.Status.ShouldBe(RunStatus.Running);

        // Nothing is as old as a little over 68 years; the run is older than one millisecond.
        (await Store.ClaimOrphanedRunsAsync(LeaseDurationCases.Longest, max: 10)).ShouldBeEmpty();
        (await ClaimOnceTheStoresClockHasPassedAsync(LeaseDurationCases.Shortest)).ShouldHaveSingleItem().Id.ShouldBe(runId);
    }

    /// <summary>
    /// Claims with a threshold that is shorter than a step of the store's clock, and asks again until the clock has passed it.
    /// </summary>
    /// <param name="threshold">The threshold.</param>
    /// <returns>The runs the first claim that took one returned, or what the last claim returned when the clock did not pass the threshold in <see cref="ClockStepBudget"/>.</returns>
    private async Task<IReadOnlyList<RunRecord>> ClaimOnceTheStoresClockHasPassedAsync(TimeSpan threshold)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew(); // real time: the store's own clock has to step past a mark, which a test cannot move

        while (true)
        {
            var claimed = await Store.ClaimOrphanedRunsAsync(threshold, max: 10, TestContext.Current.CancellationToken);

            if (claimed.Count > 0 || watch.Elapsed > ClockStepBudget)
            {
                return claimed;
            }
        }
    }

    [Fact]
    public async Task ClaimOrphanedRunsAsync_does_not_touch_a_Running_row_within_the_threshold()
    {
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId) with { StartedAt = DateTimeOffset.UtcNow });

        var claimed = await Store.ClaimOrphanedRunsAsync(
            staleAfter: TimeSpan.FromMinutes(5),
            max: 10);

        claimed.ShouldNotContain(record => record.Id == runId);
        (await Store.GetRunAsync(runId))!.Status.ShouldBe(RunStatus.Running);
    }

    [Fact]
    public async Task ClaimOrphanedRunsAsync_does_not_touch_a_Queued_row_that_has_just_started_running()
    {
        // A queued run is started a second time, as Running, when the worker runs the job.
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId) with { StartedAt = DateTimeOffset.UtcNow, Status = RunStatus.Queued });
        await Store.StartRunAsync(TestData.Run(runId) with { StartedAt = DateTimeOffset.UtcNow, Status = RunStatus.Running });

        var claimed = await Store.ClaimOrphanedRunsAsync(
            staleAfter: TimeSpan.FromMinutes(5),
            max: 10);

        claimed.ShouldNotContain(record => record.Id == runId);
        (await Store.GetRunAsync(runId))!.Status.ShouldBe(RunStatus.Running);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_run_that_starts_running_is_marked_alive_by_the_write_and_not_judged_by_the_time_it_was_opened(bool promoted)
    {
        if (!MarksAStartedRunAlive)
        {
            return;
        }

        // The opening time is the writing node's clock, an hour back here as it is on a node whose clock runs behind the
        // database's. A store that judged the run by it would close the run at the first scan, before its heartbeat writer
        // had beaten once.
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        var opened = DateTimeOffset.UtcNow.AddHours(-1);

        await Store.StartRunAsync(TestData.Run(runId) with { StartedAt = opened, Status = RunStatus.Queued });

        var running = TestData.Run(runId) with { StartedAt = opened, Status = RunStatus.Running };

        if (promoted)
        {
            (await Store.PromoteQueuedRunAsync(running)).ShouldBeTrue();
        }
        else
        {
            await Store.StartRunAsync(running);
        }

        var claimed = await Store.ClaimOrphanedRunsAsync(staleAfter: TimeSpan.FromMinutes(5), max: 10);

        claimed.ShouldNotContain(record => record.Id == runId);
        (await Store.GetRunAsync(runId))!.Status.ShouldBe(RunStatus.Running);
    }

    [Fact]
    public async Task StartRunAsync_a_second_time_leaves_the_heartbeat_the_run_already_has()
    {
        // The second start of a run (the job worker running a run the request queued, or a repeated start) must not make
        // a run that stopped beating look alive: the heartbeat is written by TouchHeartbeatAsync and by the first start
        // that runs the row, not by every start.
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId) with { StartedAt = DateTimeOffset.UtcNow });
        await Store.TouchHeartbeatAsync([runId]);

        // The heartbeat is stamped with the store's own clock, so it cannot be backdated: the test lets a short threshold pass
        // on that clock, which only the store's own time passing can move.
        await Task.Delay(TimeSpan.FromMilliseconds(400), TestContext.Current.CancellationToken); // delay: product

        await Store.StartRunAsync(TestData.Run(runId) with { StartedAt = DateTimeOffset.UtcNow });

        var claimed = await Store.ClaimOrphanedRunsAsync(
            staleAfter: TimeSpan.FromMilliseconds(200),
            max: 10);

        claimed.ShouldContain(record => record.Id == runId, "the second start did not mark the run again");
    }

    [Fact]
    public async Task ClaimOrphanedRunsAsync_never_touches_a_Queued_row_that_has_no_heartbeat()
    {
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        await Store.StartRunAsync(TestData.Run(runId) with { StartedAt = startedAt, Status = RunStatus.Queued });

        var claimed = await Store.ClaimOrphanedRunsAsync(
            staleAfter: TimeSpan.FromMinutes(5),
            max: 10);

        claimed.ShouldNotContain(record => record.Id == runId);
        (await Store.GetRunAsync(runId))!.Status.ShouldBe(RunStatus.Queued);
    }

    [Fact]
    public async Task ClaimOrphanedRunsAsync_closes_a_Queued_row_whose_heartbeat_is_stale()
    {
        // A workflow run that waits in its process for a concurrency slot is Queued and writes a
        // heartbeat; when that process is gone the heartbeat goes stale and nothing else would ever
        // close the row (the job queue does not own it).
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId) with { StartedAt = DateTimeOffset.UtcNow.AddMinutes(-10), Status = RunStatus.Queued });
        await Store.TouchHeartbeatAsync([runId]);

        // The heartbeat is stamped with the store's own clock (a database server's, for a store that shares its
        // database), so it cannot be backdated: the test lets a short threshold pass instead, on that clock, which only
        // the store's own time passing can move.
        await Task.Delay(TimeSpan.FromMilliseconds(1300)); // delay: product

        var claimed = await Store.ClaimOrphanedRunsAsync(
            staleAfter: TimeSpan.FromSeconds(1),
            max: 10);

        var record = claimed.ShouldHaveSingleItem();
        record.Id.ShouldBe(runId);
        record.Status.ShouldBe(RunStatus.Failed);
        record.Error!.Type.ShouldBe("orphaned");

        var events = new List<RunEvent>();

        await foreach (var runEvent in Store.ReadEventsAsync(runId))
        {
            events.Add(runEvent);
        }

        events[^1].Type.ShouldBe(RunEventType.RunFailed);
    }

    [Fact]
    public async Task ClaimOrphanedRunsAsync_does_not_touch_a_Queued_row_with_a_fresh_heartbeat()
    {
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId) with { StartedAt = DateTimeOffset.UtcNow.AddMinutes(-10), Status = RunStatus.Queued });
        await Store.TouchHeartbeatAsync([runId]);

        var claimed = await Store.ClaimOrphanedRunsAsync(
            staleAfter: TimeSpan.FromMinutes(5),
            max: 10);

        claimed.ShouldNotContain(record => record.Id == runId);
        (await Store.GetRunAsync(runId))!.Status.ShouldBe(RunStatus.Queued);
    }

    [Fact]
    public async Task A_run_promoted_from_Queued_to_Running_keeps_the_heartbeat_it_sent_while_it_waited()
    {
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        var queued = TestData.Run(runId) with { StartedAt = DateTimeOffset.UtcNow.AddMinutes(-10), Status = RunStatus.Queued };
        await Store.StartRunAsync(queued);
        await Store.TouchHeartbeatAsync([runId]);

        // The second write of the same run (StartRunAsync is an upsert) must not undo the heartbeat: were
        // it reset, the row would fall back to its ten-minute-old start and be closed under a live run.
        await Store.StartRunAsync(queued with { Status = RunStatus.Running });

        var claimed = await Store.ClaimOrphanedRunsAsync(
            staleAfter: TimeSpan.FromMinutes(5),
            max: 10);

        claimed.ShouldNotContain(record => record.Id == runId);
        (await Store.GetRunAsync(runId))!.Status.ShouldBe(RunStatus.Running);
    }

    [Fact]
    public async Task TouchHeartbeatAsync_refreshed_row_is_not_considered_orphaned()
    {
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        await Store.StartRunAsync(TestData.Run(runId) with { StartedAt = startedAt });

        // heartbeat_at OVERRIDES started_at: a run that signaled recently,
        // despite an old start time, must be considered alive.
        await Store.TouchHeartbeatAsync([runId]);

        var claimed = await Store.ClaimOrphanedRunsAsync(
            staleAfter: TimeSpan.FromMinutes(5),
            max: 10);

        claimed.ShouldNotContain(record => record.Id == runId);
        (await Store.GetRunAsync(runId))!.Status.ShouldBe(RunStatus.Running);
    }
}
