using Tracon.Testing.Contracts.Internal;

namespace Tracon.Testing.Contracts.Storage;

/// <summary>
/// Behavior tests for the <see cref="IRunStore"/> contract.
/// </summary>
/// <remarks>
/// The in-memory store and the PostgreSQL store must pass the same scenarios. Every scenario is a public method of this one
/// class, because the test runner finds them by inheritance, so this page grows with every rule of the run store: read the
/// source of the contract for what a scenario asks, and the protected virtual properties for the rules a store opts into.
/// </remarks>
public abstract partial class RunStoreContract : TenantIsolationContract<IRunStore>
{
    /// <inheritdoc />
    /// <remarks>
    /// The tenant is not a parameter on the interface; it is read from
    /// <see cref="ITenantContext"/>. Each hook therefore sets the current tenant first.
    /// </remarks>
    protected override async ValueTask<object> SeedAsync(string tenantId, string name, CancellationToken cancellationToken)
    {
        AmbientTenant.TenantId = tenantId;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId, name), cancellationToken);
        await Store.AppendEventAsync(TestData.Event(runId, 0), cancellationToken);

        return runId;
    }

    /// <inheritdoc />
    protected override async ValueTask<bool> ExistsAsync(string tenantId, object key)
    {
        AmbientTenant.TenantId = tenantId;

        var runId = (Guid)key;
        var record = await Store.GetRunAsync(runId);

        // The event stream must carry the same boundary; if the record is not
        // visible, its events must not be visible either.
        var events = 0;

        await foreach (var runEvent in Store.ReadEventsAsync(runId))
        {
            _ = runEvent;
            events++;
        }

        (events > 0).ShouldBe(record is not null);

        return record is not null;
    }

    /// <inheritdoc />
    protected override async ValueTask<int> CountAsync(string tenantId, CancellationToken cancellationToken)
    {
        AmbientTenant.TenantId = tenantId;
        return (await Store.QueryRunsAsync(new RunQuery(), cancellationToken)).Count;
    }

    /// <summary>
    /// The score store that writes into the SAME backend as <c>Store</c>.
    /// </summary>
    /// <returns>
    /// The score store, or <see langword="null"/> when the fixture has none.
    /// </returns>
    /// <remarks>
    /// <para>
    /// <see cref="IRunStore.GetExperimentResultsAsync"/> averages the
    /// <c>run_scores</c> rows belonging to each run, but scores are written
    /// through a DIFFERENT interface. A fixture that cannot hand back a score
    /// store pointing at the same backend skips the scenarios that need one;
    /// every store in this repository overrides this.
    /// </para>
    /// <para>
    /// Virtual and not abstract on purpose: this contract ships, and turning
    /// an existing contract class abstract would break every third-party
    /// store that already derives from it.
    /// </para>
    /// </remarks>
    protected virtual ValueTask<IRunScoreStore?> CreateScoreStoreAsync()
        => ValueTask.FromResult<IRunScoreStore?>(null);

    /// <summary>
    /// Gets whether the store under test writes a group of events whole or not at all.
    /// </summary>
    /// <remarks>
    /// <see cref="IRunStore.AppendEventsAsync"/> only promises that a failed group is reported; its default
    /// implementation writes the events before the failing one. A store that overrides the method and writes the
    /// group in one statement returns <see langword="true"/> here, and the scenarios that look for a half-written
    /// group then run. Virtual and <see langword="false"/> by default for the same reason as
    /// <see cref="CreateScoreStoreAsync"/>: a store that already derives from this contract keeps passing.
    /// </remarks>
    protected virtual bool AppendsEventGroupsAtomically => false;

    /// <summary>
    /// Gets whether the store under test moves a queued row to running in one step: a row that was closed in the meantime
    /// is never written over, whatever the order of the two writes.
    /// </summary>
    /// <remarks>
    /// <see cref="IRunStore.PromoteQueuedRunAsync"/> has a default implementation that reads the row and then writes it,
    /// which leaves a window between the two calls. A store that overrides the method and checks the status inside the
    /// write returns <see langword="true"/> here, and the scenario that races a closure against a promotion then runs.
    /// Virtual and <see langword="false"/> by default for the same reason as <see cref="AppendsEventGroupsAtomically"/>: a
    /// store that already derives from this contract keeps passing.
    /// </remarks>
    protected virtual bool PromotesQueuedRunsAtomically => false;

    /// <summary>
    /// Gets whether the store marks a run alive in the write that makes it <see cref="RunStatus.Running"/>, so that
    /// <see cref="IRunStore.ClaimOrphanedRunsAsync"/> never judges a run that has only just started by the time it was
    /// opened.
    /// </summary>
    /// <remarks>
    /// A store that shares its database between nodes does, with the database server's clock: the time a node wrote into
    /// <see cref="RunStartInfo.StartedAt"/> is that node's clock, and a node whose clock is behind would have its new run
    /// closed by the first scan. A store that keeps its rows on one node judges by <see cref="RunStartInfo.StartedAt"/>,
    /// which is the same clock, and returns <see langword="false"/> here. Virtual and <see langword="false"/> by default for
    /// the same reason as <see cref="AppendsEventGroupsAtomically"/>: a store that already derives from this contract keeps
    /// passing.
    /// </remarks>
    protected virtual bool MarksAStartedRunAlive => false;

    [Fact]
    public async Task A_completed_run_stays_completed_while_its_cost_is_being_updated()
    {
        // A maintenance cost update reads the row and writes it back. If it lands between the read and the
        // write of a completion, or the reverse, the older copy must not undo the newer change: a run that
        // finished would read as running again.
        //
        // Many runs at once, each with a burst of updates and its completion on threads of their own, all released together:
        // a store that keeps its rows in memory has a window of a few instructions between the read and the write, and a
        // completion that lands inside one of many windows, round after round, is how a store that is not atomic is caught.
        // The burst is a few updates long, not a loop that runs until the completion is done: the write lock of a store
        // with no queue for it (SQLite on Windows) kept a completion waiting for a minute behind a loop that updated
        // without a pause.
        const int Runs = 8;
        const int UpdatesPerRun = 5;
        const int Rounds = 10;
        var tenantId = AmbientTenant.TenantId;

        for (var round = 0; round < Rounds; round++)
        {
            var runIds = Enumerable.Range(0, Runs).Select(static _ => TraconId.NewId()).ToArray();

            foreach (var runId in runIds)
            {
                await Store.StartRunAsync(TestData.Run(runId));
            }

            SimultaneousCalls.Run(
                Runs * 2,
                index =>
                {
                    var runId = runIds[index % Runs];

                    if (index < Runs)
                    {
                        for (var update = 0; update < UpdatesPerRun; update++)
                        {
                            Store.UpdateRunCostAsync(
                                runId,
                                new RunCost { InputCost = 1m, Currency = "USD", Source = PricingSource.Configuration },
                                tenantId).AsTask().GetAwaiter().GetResult();
                        }
                    }
                    else
                    {
                        Store.CompleteRunAsync(new RunCompletion
                        {
                            RunId = runId,
                            Status = RunStatus.Completed,
                            CompletedAt = DateTimeOffset.UtcNow,
                        }).AsTask().GetAwaiter().GetResult();
                    }
                });

            foreach (var runId in runIds)
            {
                (await Store.GetRunAsync(runId))!.Status.ShouldBe(RunStatus.Completed, $"round {round}: a finished run was written back as running by a concurrent cost update");
            }
        }
    }

    [Fact]
    public async Task StartRunAsync_upserts_when_called_twice_with_the_same_id()
    {
        // A queued run is first written as Queued, then written again
        // with the SAME id (default Running) once the worker actually picks up
        // the job. The second call must NOT open a new row -- it must UPDATE
        // the existing row.
        var runId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(runId) with { Status = RunStatus.Queued });

        var queued = await Store.GetRunAsync(runId);
        queued.ShouldNotBeNull();
        queued!.Status.ShouldBe(RunStatus.Queued);

        await Store.StartRunAsync(TestData.Run(runId));

        var running = await Store.GetRunAsync(runId);
        running.ShouldNotBeNull();
        running!.Status.ShouldBe(RunStatus.Running);

        (await Store.QueryRunsAsync(new RunQuery { OnlyRootRuns = false }))
            .Count(record => record.Id == runId).ShouldBe(1);
    }

    [Fact]
    public async Task PromoteQueuedRunAsync_moves_a_queued_row_to_running_and_keeps_what_the_first_write_knew()
    {
        // The write that takes a run out of the queue is the StartRunAsync write with a guard: the same COALESCE of the
        // attribution and the link, the same status change.
        var runId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(runId) with
        {
            Status = RunStatus.Queued,
            UserId = "user-1",
            Labels = new Dictionary<string, string>(StringComparer.Ordinal) { ["team"] = "payments" },
        });

        (await Store.PromoteQueuedRunAsync(TestData.Run(runId))).ShouldBeTrue();

        var running = (await Store.GetRunAsync(runId)).ShouldNotBeNull();

        running.Status.ShouldBe(RunStatus.Running);
        running.UserId.ShouldBe("user-1");
        running.Labels.ShouldNotBeNull()["team"].ShouldBe("payments");
        (await Store.QueryRunsAsync(new RunQuery { OnlyRootRuns = false })).Count(record => record.Id == runId).ShouldBe(1);
    }

    [Fact]
    public async Task PromoteQueuedRunAsync_stamps_the_row_with_the_tenant_of_the_start_and_another_tenant_does_not_see_it()
    {
        // The tenant of a start is the ambient one unless the call names its own (workflows and the job queue do), and the
        // promotion is the same write: it stamps the same tenant and leaves the row to that tenant.
        AmbientTenant.TenantId = TenantA;

        var ambient = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(ambient) with { Status = RunStatus.Queued });
        (await Store.PromoteQueuedRunAsync(TestData.Run(ambient))).ShouldBeTrue();
        (await Store.GetRunAsync(ambient))!.TenantId.ShouldBe(TenantA);

        var named = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(named) with { Status = RunStatus.Queued, TenantId = TenantB });
        (await Store.PromoteQueuedRunAsync(TestData.Run(named) with { TenantId = TenantB })).ShouldBeTrue();
        (await Store.GetRunAsync(named)).ShouldBeNull("the row is the other tenant's, whatever the ambient tenant of the call was");

        AmbientTenant.TenantId = TenantB;

        (await Store.GetRunAsync(ambient)).ShouldBeNull("another tenant does not see the promoted row");
        (await Store.GetRunAsync(named))!.Status.ShouldBe(RunStatus.Running);
    }

    [Fact]
    public async Task StartRunAsync_refuses_an_id_another_tenant_holds_and_leaves_that_row_as_it_was()
    {
        // A row never changes hands. The start is an upsert, so a caller that names an id a run of another tenant holds would
        // otherwise take the row over: its events, its tool calls and its usage would be read as the new tenant's.
        AmbientTenant.TenantId = TenantA;

        var running = TraconId.NewId();
        var queued = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(running, "tenant-a-agent") with { UserId = "ada" });
        await Store.StartRunAsync(TestData.Run(queued, "tenant-a-queued") with { Status = RunStatus.Queued });

        AmbientTenant.TenantId = TenantB;

        await Should.ThrowAsync<TraconException>(async () => await Store.StartRunAsync(TestData.Run(running, "tenant-b-agent")));

        try
        {
            (await Store.PromoteQueuedRunAsync(TestData.Run(queued, "tenant-b-queued"))).ShouldBeFalse("a promotion writes nothing over another tenant's row");
        }
        catch (TraconException)
        {
            // A store that leaves the promotion to the default implementation refuses it the way it refuses the start.
        }

        (await Store.GetRunAsync(running)).ShouldBeNull("the row is not the other tenant's");

        AmbientTenant.TenantId = TenantA;

        var kept = (await Store.GetRunAsync(running)).ShouldNotBeNull();

        kept.TenantId.ShouldBe(TenantA);
        kept.AgentName.ShouldBe("tenant-a-agent");
        kept.UserId.ShouldBe("ada");

        var stillQueued = (await Store.GetRunAsync(queued)).ShouldNotBeNull();

        stillQueued.Status.ShouldBe(RunStatus.Queued);
        stillQueued.AgentName.ShouldBe("tenant-a-queued");

        // The owner starts its own row again, as a queued run does when the worker moves it on.
        (await Store.StartRunAsync(TestData.Run(running, "tenant-a-agent"))).TenantId.ShouldBe(TenantA);
    }

    [Fact]
    public async Task PromoteQueuedRunAsync_writes_the_row_when_there_is_none()
    {
        // The write that opened the row is best effort: a run whose first write failed still gets its row here.
        var runId = TraconId.NewId();

        (await Store.PromoteQueuedRunAsync(TestData.Run(runId))).ShouldBeTrue();

        (await Store.GetRunAsync(runId)).ShouldNotBeNull().Status.ShouldBe(RunStatus.Running);
    }

    [Theory]
    [InlineData(RunStatus.Completed)]
    [InlineData(RunStatus.Failed)]
    [InlineData(RunStatus.Canceled)]
    public async Task PromoteQueuedRunAsync_leaves_a_row_that_was_closed_while_it_waited_as_it_is(RunStatus closedAs)
    {
        // The job of a run that waits for a slot is cancelled on another instance, which closes the row because it does
        // not hold the run. The promotion that follows must not write Running over a closed row.
        var runId = TraconId.NewId();
        var closedAt = DateTimeOffset.UtcNow;

        await Store.StartRunAsync(TestData.Run(runId, "queued-agent") with { Status = RunStatus.Queued });
        await Store.CompleteRunAsync(new RunCompletion { RunId = runId, Status = closedAs, CompletedAt = closedAt });

        (await Store.PromoteQueuedRunAsync(TestData.Run(runId, "promoted-agent"))).ShouldBeFalse();

        var row = (await Store.GetRunAsync(runId)).ShouldNotBeNull();

        row.Status.ShouldBe(closedAs);
        row.CompletedAt.ShouldNotBeNull();
        row.AgentName.ShouldBe("queued-agent", "a row that was left alone is not rewritten");
    }

    [Fact]
    public async Task PromoteQueuedRunAsync_leaves_a_row_that_already_runs_as_it_is()
    {
        var runId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(runId, "first-agent"));

        (await Store.PromoteQueuedRunAsync(TestData.Run(runId, "second-agent"))).ShouldBeFalse();

        (await Store.GetRunAsync(runId)).ShouldNotBeNull().AgentName.ShouldBe("first-agent");
    }

    [Fact]
    public async Task PromoteQueuedRunAsync_never_writes_over_a_closure_that_lands_with_it()
    {
        if (!PromotesQueuedRunsAtomically)
        {
            return;
        }

        // Many queued rows, each closed and promoted from threads released together. Whichever write lands first, the row
        // ends closed: a promotion that read Queued and wrote after the closure reopens the row, which is how a check that
        // is not part of the write is caught.
        const int Runs = 8;
        const int Rounds = 10;

        for (var round = 0; round < Rounds; round++)
        {
            var runIds = Enumerable.Range(0, Runs).Select(static _ => TraconId.NewId()).ToArray();

            foreach (var runId in runIds)
            {
                await Store.StartRunAsync(TestData.Run(runId) with { Status = RunStatus.Queued });
            }

            SimultaneousCalls.Run(
                Runs * 2,
                index =>
                {
                    var runId = runIds[index % Runs];

                    if (index < Runs)
                    {
                        Store.PromoteQueuedRunAsync(TestData.Run(runId)).AsTask().GetAwaiter().GetResult();
                    }
                    else
                    {
                        Store.CompleteRunAsync(new RunCompletion
                        {
                            RunId = runId,
                            Status = RunStatus.Canceled,
                            CompletedAt = DateTimeOffset.UtcNow,
                        }).AsTask().GetAwaiter().GetResult();
                    }
                });

            foreach (var runId in runIds)
            {
                (await Store.GetRunAsync(runId))!.Status.ShouldBe(RunStatus.Canceled, $"round {round}: a closed run was written back as running by a promotion that read it queued");
            }
        }
    }

    [Fact]
    public async Task StartRunAsync_return_value_carries_the_coalesced_attribution()
    {
        // The RETURN VALUE, not a follow-up GetRunAsync: a caller that reads
        // only what StartRunAsync hands back must see the same attribution
        // a query would report immediately after.
        var runId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(runId) with
        {
            Status = RunStatus.Queued,
            UserId = "user-1",
            Labels = new Dictionary<string, string>(StringComparer.Ordinal) { ["team"] = "payments" },
        });

        var second = await Store.StartRunAsync(TestData.Run(runId));

        second.UserId.ShouldBe("user-1");
        second.Labels.ShouldNotBeNull();
        second.Labels["team"].ShouldBe("payments");
    }

    [Fact]
    public async Task StartRunAsync_return_value_is_the_run_a_read_reports()
    {
        // The text and the time the row holds, not the text and the time of the call: a SQL store writes U+0000 as
        // U+FFFD and PostgreSQL keeps microseconds, so a record built from the call differs from the next read.
        var runId = TraconId.NewId();

        var started = await Store.StartRunAsync(TestData.Run(runId, "agent\0name") with
        {
            SessionId = "session\0one",
            ModelId = "model\0one",
            ModelProvider = "provider\0one",
            Variant = "variant\0one",
            WorkflowName = "workflow\0one",
            StartedAt = new DateTimeOffset(2026, 11, 4, 9, 30, 15, TimeSpan.Zero).AddTicks(7),
        });

        var read = (await Store.GetRunAsync(runId)).ShouldNotBeNull();

        started.AgentName.ShouldBe(read.AgentName);
        started.SessionId.ShouldBe(read.SessionId);
        started.ModelId.ShouldBe(read.ModelId);
        started.ModelProvider.ShouldBe(read.ModelProvider);
        started.Variant.ShouldBe(read.Variant);
        started.WorkflowName.ShouldBe(read.WorkflowName);
        started.StartedAt.ShouldBe(read.StartedAt);
    }

    [Fact]
    public async Task StartRunAsync_return_value_carries_the_continuation_link_the_row_kept()
    {
        // The link is written once by the party that opens the continuation; the engine that runs it writes the row
        // again without knowing the link, and the row keeps it. What the second call hands back must say so.
        var parentId = TraconId.NewId();
        var runId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(parentId));
        await Store.StartRunAsync(TestData.Run(runId) with { Status = RunStatus.Queued, ContinuedFromRunId = parentId });

        var second = await Store.StartRunAsync(TestData.Run(runId));

        second.ContinuedFromRunId.ShouldBe(parentId);
        (await Store.GetRunAsync(runId))!.ContinuedFromRunId.ShouldBe(parentId);
    }

    /// <summary>
    /// A run that is retried keeps its identity, so the second attempt must
    /// continue the event stream instead of restarting it.
    /// </summary>
    /// <remarks>
    /// Without it the writer restarted at zero on every lease takeover, hit
    /// the unique <c>(run_id, seq)</c> key, disabled itself for the rest of the
    /// run, and then skipped the completion write. The job reported Completed
    /// while the run stayed in <see cref="RunStatus.Running"/> forever. A store
    /// answers this question so the writer never has to guess.
    /// </remarks>
    [Fact]
    public async Task The_last_event_sequence_is_readable()
    {
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        (await Store.GetLastEventSequenceAsync(runId)).ShouldBeNull();

        await Store.AppendEventAsync(TestData.Event(runId, 0));
        (await Store.GetLastEventSequenceAsync(runId)).ShouldBe(0);

        await Store.AppendEventAsync(TestData.Event(runId, 1));
        await Store.AppendEventAsync(TestData.Event(runId, 2));
        (await Store.GetLastEventSequenceAsync(runId)).ShouldBe(2);
    }

    [Fact]
    public async Task An_unknown_run_has_no_last_event_sequence()
        => (await Store.GetLastEventSequenceAsync(TraconId.NewId())).ShouldBeNull();

    [Fact]
    public async Task Reusing_a_sequence_number_is_rejected()
    {
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));
        await Store.AppendEventAsync(TestData.Event(runId, 0));

        // A duplicate Sequence is a caller error, not a legitimate retry: it
        // must be rejected, not silently ignored (which would hide the
        // duplicate) and not silently accepted a second time (which would
        // leave a gap the append-only stream never explains).
        await Should.ThrowAsync<TraconException>(
            async () => await Store.AppendEventAsync(TestData.Event(runId, 0)));

        var sequences = new List<long>();

        await foreach (var runEvent in Store.ReadEventsAsync(runId))
        {
            sequences.Add(runEvent.Sequence);
        }

        sequences.ShouldBe([0]);
    }

    // --- AppendEventsAsync: a group of events in one call ---

    private async Task<List<RunEvent>> ReadEventsOfAsync(Guid runId)
    {
        var events = new List<RunEvent>();

        await foreach (var runEvent in Store.ReadEventsAsync(runId))
        {
            events.Add(runEvent);
        }

        return events;
    }

    // A run that is running is marked when it starts, and the mark is the store's own clock (a database server's, for a
    // store that shares its database), so it cannot be backdated: a test that needs an orphan lets a short threshold pass.
    // The start time some of these runs are given (ten minutes back) is what a store that keeps no mark of its own ages a
    // run by; a store that marks a run when it starts ages the mark, and the start time does not matter to it.
    private static readonly TimeSpan OrphanThreshold = TimeSpan.FromMilliseconds(200);

    /// <summary>The longest, in time, a claim with a threshold shorter than the store's clock step is asked again.</summary>
    private static readonly TimeSpan ClockStepBudget = TimeSpan.FromSeconds(10);

    // --- Cross-instance run cancellation ---

    private static readonly TimeSpan CancelTimeTolerance = TimeSpan.FromSeconds(1);
}
