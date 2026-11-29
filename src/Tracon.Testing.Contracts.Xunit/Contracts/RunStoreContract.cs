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

    [Fact]
    public async Task AppendEventsAsync_writes_every_event_of_the_group_and_keeps_its_fields()
    {
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        // Microseconds are the finest precision every store keeps; the offset is not UTC on purpose: the instant
        // is what the store keeps, not the offset the caller wrote it with.
        var at = new DateTimeOffset(2026, 11, 7, 13, 30, 15, 123, TimeSpan.FromHours(3)).AddTicks(4560);

        await Store.AppendEventsAsync(
        [
            new RunEvent { RunId = runId, Sequence = 0, Type = RunEventType.MessageDelta, Timestamp = at, Text = "first" },
            new RunEvent
            {
                RunId = runId,
                Sequence = 1,
                Type = RunEventType.ToolInvoking,
                Timestamp = at.AddSeconds(1),
                Text = "calling",
                ToolName = "get_order_status",
                ToolCallId = "call-1",
                Payload = """{"orderId":42}""",
            },
            new RunEvent
            {
                RunId = runId,
                Sequence = 2,
                Type = RunEventType.Custom,
                Timestamp = at.AddSeconds(2),
                CustomType = "contoso.preview-ready",
            },
            new RunEvent { RunId = runId, Sequence = 3, Type = RunEventType.RunCompleted, Timestamp = at.AddSeconds(3) },
        ]);

        var events = await ReadEventsOfAsync(runId);

        events.Select(static runEvent => runEvent.Sequence).ShouldBe([0, 1, 2, 3]);
        events.Select(static runEvent => runEvent.Type).ShouldBe(
            [RunEventType.MessageDelta, RunEventType.ToolInvoking, RunEventType.Custom, RunEventType.RunCompleted]);

        events[0].Text.ShouldBe("first");
        events[0].ToolName.ShouldBeNull();
        events[0].Payload.ShouldBeNull();
        events[0].CustomType.ShouldBeNull();

        events[1].Text.ShouldBe("calling");
        events[1].ToolName.ShouldBe("get_order_status");
        events[1].ToolCallId.ShouldBe("call-1");
        events[1].Payload.ShouldBe("""{"orderId":42}""");
        events[1].CustomType.ShouldBeNull();

        events[2].CustomType.ShouldBe("contoso.preview-ready");
        events[2].Text.ShouldBeNull();

        events[3].Text.ShouldBeNull();

        for (var i = 0; i < events.Count; i++)
        {
            events[i].RunId.ShouldBe(runId);
            events[i].Timestamp.UtcDateTime.ShouldBe(at.AddSeconds(i).UtcDateTime, TimeSpan.FromMilliseconds(1));
        }

        (await Store.GetLastEventSequenceAsync(runId)).ShouldBe(3);
    }

    [Fact]
    public async Task AppendEventsAsync_keeps_text_that_looks_like_the_wire_format()
    {
        // The SQL stores hand a group over as one JSON document. A text that is itself JSON, or that holds a quote, a
        // backslash, a control character, a line separator or a character outside the basic plane, must come back
        // exactly as it went in.
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        string[] texts =
        [
            """{"seq":99,"type":7,"text":"x"}""",
            "quote \" backslash \\ slash / tab \t newline \n carriage \r",
            "control \u0001\u001f separator \u2028\u2029 naïve café 日本語 😀",
            "]},{\"seq\":100",
            new string('x', 8 * 1024),
            " ",
        ];

        await Store.AppendEventsAsync(
            [.. texts.Select((text, index) => TestData.Event(runId, index) with { Text = text, Payload = text })]);

        var events = await ReadEventsOfAsync(runId);

        events.Count.ShouldBe(texts.Length);

        for (var i = 0; i < texts.Length; i++)
        {
            events[i].Text.ShouldBe(texts[i]);
            events[i].Payload.ShouldBe(texts[i]);
        }
    }

    [Fact]
    public async Task AppendEventsAsync_accepts_a_group_far_larger_than_any_statement_parameter_limit()
    {
        // A store that turned each event into its own statement parameters would meet a limit (SQL Server stops
        // at 2 100) long before this group ends.
        const int Count = 500;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        await Store.AppendEventsAsync([.. Enumerable.Range(0, Count).Select(index => TestData.Event(runId, index))]);

        var events = await ReadEventsOfAsync(runId);

        events.Count.ShouldBe(Count);
        events.Select(static runEvent => runEvent.Sequence).ShouldBe(Enumerable.Range(0, Count).Select(static index => (long)index));
        events[Count - 1].Text.ShouldBe($"chunk {Count - 1}");
    }

    [Fact]
    public async Task AppendEventsAsync_continues_where_an_earlier_group_and_a_single_event_left_off()
    {
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        await Store.AppendEventsAsync([TestData.Event(runId, 0), TestData.Event(runId, 1)]);
        await Store.AppendEventAsync(TestData.Event(runId, 2));
        await Store.AppendEventsAsync([TestData.Event(runId, 3), TestData.Event(runId, 4)]);

        (await ReadEventsOfAsync(runId)).Select(static runEvent => runEvent.Sequence).ShouldBe([0, 1, 2, 3, 4]);
        (await Store.GetLastEventSequenceAsync(runId)).ShouldBe(4);
    }

    [Fact]
    public async Task AppendEventsAsync_with_no_event_writes_nothing_and_is_not_an_error()
    {
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        await Store.AppendEventsAsync([]);

        (await ReadEventsOfAsync(runId)).ShouldBeEmpty();
        (await Store.GetLastEventSequenceAsync(runId)).ShouldBeNull();
    }

    [Fact]
    public async Task AppendEventsAsync_cannot_append_to_a_nonexistent_run()
    {
        var unknown = TraconId.NewId();

        await Should.ThrowAsync<TraconException>(
            async () => await Store.AppendEventsAsync([TestData.Event(unknown, 0), TestData.Event(unknown, 1)]));
    }

    [Fact]
    public async Task AppendEventsAsync_rejects_a_duplicate_sequence()
    {
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));
        await Store.AppendEventAsync(TestData.Event(runId, 0) with { Text = "original" });

        // The same rule as for a single event: a sequence number that is taken is a caller error, and it is reported.
        await Should.ThrowAsync<TraconException>(
            async () => await Store.AppendEventsAsync([TestData.Event(runId, 1), TestData.Event(runId, 0)]));

        // Whatever else happened, the event that was there is untouched.
        var original = (await ReadEventsOfAsync(runId)).Single(static runEvent => runEvent.Sequence == 0);
        original.Text.ShouldBe("original");

        if (AppendsEventGroupsAtomically)
        {
            (await ReadEventsOfAsync(runId)).Select(static runEvent => runEvent.Sequence).ShouldBe([0]);
        }
    }

    [Fact]
    public async Task AppendEventsAsync_rejects_a_sequence_repeated_inside_the_group()
    {
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        await Should.ThrowAsync<TraconException>(
            async () => await Store.AppendEventsAsync([TestData.Event(runId, 0), TestData.Event(runId, 1), TestData.Event(runId, 1)]));

        if (AppendsEventGroupsAtomically)
        {
            (await ReadEventsOfAsync(runId)).ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task AppendEventsAsync_stores_a_NUL_character_in_a_text_or_fails_in_neither_direction()
    {
        // The single-event contract says a NUL is kept or replaced and never refused; a group holds to it.
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        await Store.AppendEventsAsync(
        [
            TestData.Event(runId, 0) with { Text = "before\0after" },
            TestData.Event(runId, 1) with { Text = "plain", Payload = "pay\0load" },
        ]);

        var events = await ReadEventsOfAsync(runId);

        events.Count.ShouldBe(2);
        events[0].Text.ShouldBeOneOf("before\0after", "before�after");
        events[1].Text.ShouldBe("plain");
        events[1].Payload.ShouldBeOneOf("pay\0load", "pay�load");
    }

    [Fact]
    public async Task AppendEventsAsync_does_not_write_with_the_wrong_expected_tenant()
    {
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        // A group carries the tenant of its events, exactly as a single event does: another tenant's group writes no
        // row at all, not even the first.
        await Should.ThrowAsync<TraconException>(async () =>
            await Store.AppendEventsAsync(
            [
                TestData.Event(runId, 0) with { TenantId = TenantB },
                TestData.Event(runId, 1) with { TenantId = TenantB },
            ]));

        (await ReadEventsOfAsync(runId)).ShouldBeEmpty();

        // The correct tenant succeeds; the condition is not too narrow.
        await Store.AppendEventsAsync(
        [
            TestData.Event(runId, 0) with { TenantId = TenantA },
            TestData.Event(runId, 1) with { TenantId = TenantA },
        ]);

        (await ReadEventsOfAsync(runId)).Count.ShouldBe(2);
    }

    /// <remarks>
    /// A store matches a tenant identifier case-insensitively everywhere else, so one group whose events spell the
    /// tenant in two letter cases is one group. A store that compares the raw text rejects it as mixed tenants.
    /// </remarks>
    [Fact]
    public async Task AppendEventsAsync_takes_tenant_ids_that_differ_only_in_letter_case_as_one_tenant()
    {
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        await Store.AppendEventsAsync(
        [
            TestData.Event(runId, 0) with { TenantId = "Tenant-A" },
            TestData.Event(runId, 1) with { TenantId = "TENANT-A" },
        ]);

        (await ReadEventsOfAsync(runId)).Count.ShouldBe(2);

        // The fold is not a looser comparison: another tenant in the same group is still refused.
        await Should.ThrowAsync<ArgumentException>(async () =>
            await Store.AppendEventsAsync(
            [
                TestData.Event(runId, 2) with { TenantId = "Tenant-A" },
                TestData.Event(runId, 3) with { TenantId = "Tenant-B" },
            ]));

        (await ReadEventsOfAsync(runId)).Count.ShouldBe(2);
    }

    [Fact]
    public async Task AppendEventsAsync_without_an_expected_tenant_performs_no_tenant_check()
    {
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        await Store.AppendEventsAsync([TestData.Event(runId, 0), TestData.Event(runId, 1)]);

        (await ReadEventsOfAsync(runId)).Count.ShouldBe(2);
    }

    [Fact]
    public async Task Canceled_token_throws_on_the_first_step_of_the_event_stream()
    {
        using var source = new CancellationTokenSource();
        await source.CancelAsync();

        // 🚨 A stream is lazy: the body of the iterator does not run until the
        // first step. The promise is that this FIRST step throws -- on a run
        // with no events as much as on a full one, which is the case an
        // implementation that only checks the token between yields misses.
        await Should.ThrowAsync<OperationCanceledException>(async () =>
        {
            await foreach (var runEvent in Store.ReadEventsAsync(TraconId.NewId(), cancellationToken: source.Token))
            {
                _ = runEvent;
            }
        });
    }

    [Fact]
    public async Task Events_are_read_in_sequence_order()
    {
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        for (var i = 0; i < 5; i++)
        {
            await Store.AppendEventAsync(TestData.Event(runId, i));
        }

        var sequences = new List<long>();

        await foreach (var runEvent in Store.ReadEventsAsync(runId, fromSequence: 2))
        {
            sequences.Add(runEvent.Sequence);
        }

        sequences.ShouldBe([2, 3, 4]);
    }

    [Fact]
    public async Task Event_fields_round_trip()
    {
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        await Store.AppendEventAsync(new RunEvent
        {
            RunId = runId,
            Sequence = 0,
            Type = RunEventType.ToolInvoking,
            Timestamp = DateTimeOffset.UtcNow,
            Text = "text",
            ToolName = "get_order_status",
            ToolCallId = "call-1",
            Payload = "orderId=42",
        });

        var events = new List<RunEvent>();

        await foreach (var runEvent in Store.ReadEventsAsync(runId))
        {
            events.Add(runEvent);
        }

        var single = events.ShouldHaveSingleItem();
        single.Type.ShouldBe(RunEventType.ToolInvoking);
        single.Text.ShouldBe("text");
        single.ToolName.ShouldBe("get_order_status");
        single.ToolCallId.ShouldBe("call-1");
        single.Payload.ShouldBe("orderId=42");
    }

    [Fact]
    public async Task Custom_event_custom_type_round_trips_and_stays_null_for_every_other_type()
    {
        // CustomType is the only field the Custom escape hatch
        // adds to the wire; every store (in-memory and all three SQL
        // dialects) must carry it through unchanged, and must NOT invent one
        // for a built-in event type that never set it.
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        await Store.AppendEventAsync(new RunEvent
        {
            RunId = runId,
            Sequence = 0,
            Type = RunEventType.Custom,
            Timestamp = DateTimeOffset.UtcNow,
            CustomType = "contoso.preview-ready",
        });

        await Store.AppendEventAsync(new RunEvent
        {
            RunId = runId,
            Sequence = 1,
            Type = RunEventType.ToolInvoking,
            Timestamp = DateTimeOffset.UtcNow,
            ToolName = "get_order_status",
        });

        var events = new List<RunEvent>();

        await foreach (var runEvent in Store.ReadEventsAsync(runId))
        {
            events.Add(runEvent);
        }

        events.Count.ShouldBe(2);
        events[0].Type.ShouldBe(RunEventType.Custom);
        events[0].CustomType.ShouldBe("contoso.preview-ready");
        events[1].Type.ShouldBe(RunEventType.ToolInvoking);
        events[1].CustomType.ShouldBeNull();
    }

    [Fact]
    public async Task Event_cannot_be_appended_to_a_nonexistent_run()
        => await Should.ThrowAsync<TraconException>(
            async () => await Store.AppendEventAsync(TestData.Event(TraconId.NewId(), 0)));

    [Fact]
    public async Task Nonexistent_run_cannot_be_completed()
        => await Should.ThrowAsync<TraconException>(
            async () => await Store.CompleteRunAsync(new RunCompletion
            {
                RunId = TraconId.NewId(),
                Status = RunStatus.Completed,
                CompletedAt = DateTimeOffset.UtcNow,
            }));

    [Fact]
    public async Task Nonexistent_run_returns_empty_events()
    {
        var events = new List<RunEvent>();

        await foreach (var runEvent in Store.ReadEventsAsync(TraconId.NewId()))
        {
            events.Add(runEvent);
        }

        events.ShouldBeEmpty();
    }

    [Fact]
    public async Task Completion_updates_the_summary()
    {
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        var completedAt = DateTimeOffset.UtcNow;

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Failed,
            CompletedAt = completedAt,
            EventCount = 7,
            Usage = new RunUsage { InputTokens = 10, OutputTokens = 20, TotalTokens = 30 },
            Error = new RunError { Type = "System.InvalidOperationException", Message = "boom" },
        });

        var record = await Store.GetRunAsync(runId);

        record.ShouldNotBeNull();
        record.Status.ShouldBe(RunStatus.Failed);
        record.EventCount.ShouldBe(7);
        record.CompletedAt.ShouldNotBeNull();
        record.Usage.ShouldNotBeNull();
        record.Usage.InputTokens.ShouldBe(10);
        record.Usage.OutputTokens.ShouldBe(20);
        record.Usage.TotalTokens.ShouldBe(30);
        record.Error.ShouldNotBeNull();
        record.Error.Type.ShouldBe("System.InvalidOperationException");
        record.Error.Message.ShouldBe("boom");
    }

    [Fact]
    public async Task Completion_overrides_the_model_id_when_a_fallback_answered()
    {
        // runs.model_id is written at start from the PRIMARY
        // binding, before it is known whether a ModelBinding.Fallbacks link
        // will answer instead; CompleteRunAsync corrects it so
        // GetStatisticsAsync's ByModel breakdown groups by the model that
        // really ran.
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId) with { ModelId = "primary-model" });

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            ModelId = "fallback-model",
        });

        (await Store.GetRunAsync(runId))!.ModelId.ShouldBe("fallback-model");
    }

    [Fact]
    public async Task Completion_leaves_the_model_id_unchanged_when_no_override_is_given()
    {
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId) with { ModelId = "primary-model" });

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
        });

        (await Store.GetRunAsync(runId))!.ModelId.ShouldBe("primary-model");
    }

    [Fact]
    public async Task Completion_overrides_the_model_provider_when_a_fallback_answered()
    {
        // runs.model_provider is written at start from the
        // PRIMARY binding and corrected at completion the same way model_id is,
        // when a ModelBinding.Fallbacks link answered instead.
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId) with { ModelId = "primary-model", ModelProvider = "primary" });

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            ModelId = "fallback-model",
            ModelProvider = "fallback",
        });

        (await Store.GetRunAsync(runId))!.ModelProvider.ShouldBe("fallback");
    }

    [Fact]
    public async Task Completion_leaves_the_model_provider_unchanged_when_no_override_is_given()
    {
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId) with { ModelId = "primary-model", ModelProvider = "primary" });

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
        });

        (await Store.GetRunAsync(runId))!.ModelProvider.ShouldBe("primary");
    }

    [Fact]
    public async Task Completion_stores_error_class_and_fingerprint()
    {
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Failed,
            CompletedAt = DateTimeOffset.UtcNow,
            Error = new RunError
            {
                Type = "content_filtered",
                Message = "response filtered",
                Class = RunErrorClass.ContentFiltered,
                Fingerprint = "abc123",
            },
        });

        var record = await Store.GetRunAsync(runId);

        record.ShouldNotBeNull();
        record.Error.ShouldNotBeNull();
        record.Error.Class.ShouldBe(RunErrorClass.ContentFiltered);
        record.Error.Fingerprint.ShouldBe("abc123");
    }

    [Fact]
    public async Task Token_info_stays_null_when_absent()
    {
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
        });

        (await Store.GetRunAsync(runId))!.Usage.ShouldBeNull();
    }

    // ---------------------------------------------------------------------
    // Run attribution and the token breakdown.
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Attribution_round_trips()
    {
        var runId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(runId) with
        {
            UserId = "user-1",
            Labels = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["team"] = "payments",
                ["ticket"] = "OPS-1",
            },
        });

        var record = await Store.GetRunAsync(runId);

        record.ShouldNotBeNull();
        record.UserId.ShouldBe("user-1");
        record.Labels.ShouldNotBeNull();
        record.Labels.Count.ShouldBe(2);
        record.Labels["team"].ShouldBe("payments");
        record.Labels["ticket"].ShouldBe("OPS-1");
    }

    [Fact]
    public async Task ContinuedFromRunId_round_trips()
    {
        var sourceRunId = TraconId.NewId();
        var continuationRunId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(sourceRunId));
        await Store.StartRunAsync(TestData.Run(continuationRunId) with { ContinuedFromRunId = sourceRunId });

        var source = await Store.GetRunAsync(sourceRunId);
        var continuation = await Store.GetRunAsync(continuationRunId);

        source.ShouldNotBeNull();
        source.ContinuedFromRunId.ShouldBeNull();

        continuation.ShouldNotBeNull();
        continuation.ContinuedFromRunId.ShouldBe(sourceRunId);
    }

    /// <summary>
    /// The continuation link survives the second start of the same run, like the
    /// attribution does.
    /// </summary>
    /// <remarks>
    /// Workflow recovery writes the continuation's row first, with the link, and
    /// the workflow engine then starts the same run again without knowing the
    /// link. A plain overwrite erased the chain, and the run that continued the
    /// work no longer pointed at the run it continued.
    /// </remarks>
    [Fact]
    public async Task A_second_start_without_a_continuation_link_keeps_the_first_one()
    {
        var sourceRunId = TraconId.NewId();
        var continuationRunId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(sourceRunId));
        await Store.StartRunAsync(TestData.Run(continuationRunId) with
        {
            Status = RunStatus.Queued,
            ContinuedFromRunId = sourceRunId,
        });

        await Store.StartRunAsync(TestData.Run(continuationRunId));

        var continuation = await Store.GetRunAsync(continuationRunId);

        continuation.ShouldNotBeNull();
        continuation.Status.ShouldBe(RunStatus.Running);
        continuation.ContinuedFromRunId.ShouldBe(sourceRunId);
    }

    /// <summary>
    /// A queued workflow row keeps what it was queued with when the engine starts
    /// the same run.
    /// </summary>
    /// <remarks>
    /// The HTTP layer writes the queued row, where the caller is known; the
    /// workflow engine writes it again in a background worker, where the caller
    /// is not. The row must still name the workflow, its session and the caller.
    /// </remarks>
    [Fact]
    public async Task A_queued_workflow_row_keeps_its_workflow_session_and_attribution_when_it_starts()
    {
        var runId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(runId, "nightly-report") with
        {
            Status = RunStatus.Queued,
            Kind = RunKind.Workflow,
            WorkflowName = "nightly-report",
            SessionId = "production-42",
            UserId = "user-1",
            Labels = new Dictionary<string, string>(StringComparer.Ordinal) { ["team"] = "payments" },
        });

        var queued = await Store.GetRunAsync(runId);

        queued.ShouldNotBeNull();
        queued.Status.ShouldBe(RunStatus.Queued);
        queued.Kind.ShouldBe(RunKind.Workflow);
        queued.WorkflowName.ShouldBe("nightly-report");
        queued.SessionId.ShouldBe("production-42");

        await Store.StartRunAsync(TestData.Run(runId, "nightly-report") with
        {
            Kind = RunKind.Workflow,
            WorkflowName = "nightly-report",
            SessionId = "production-42",
        });

        var started = await Store.GetRunAsync(runId);

        started.ShouldNotBeNull();
        started.Status.ShouldBe(RunStatus.Running);
        started.Kind.ShouldBe(RunKind.Workflow);
        started.WorkflowName.ShouldBe("nightly-report");
        started.SessionId.ShouldBe("production-42");
        started.UserId.ShouldBe("user-1");
        started.Labels.ShouldNotBeNull()["team"].ShouldBe("payments");
    }

    /// <summary>A chain is walked forward by asking for the runs that continue a given run.</summary>
    [Fact]
    public async Task Query_filters_by_the_run_a_continuation_continues()
    {
        var sourceRunId = TraconId.NewId();
        var firstContinuation = TraconId.NewId();
        var secondContinuation = TraconId.NewId();
        var unrelated = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(sourceRunId));
        await Store.StartRunAsync(TestData.Run(firstContinuation) with { ContinuedFromRunId = sourceRunId });
        await Store.StartRunAsync(TestData.Run(secondContinuation) with { ContinuedFromRunId = firstContinuation });
        await Store.StartRunAsync(TestData.Run(unrelated));

        var ofSource = await Store.QueryRunsAsync(new RunQuery { ContinuedFromRunId = sourceRunId });
        var ofFirst = await Store.QueryRunsAsync(new RunQuery { ContinuedFromRunId = firstContinuation });
        var ofLast = await Store.QueryRunsAsync(new RunQuery { ContinuedFromRunId = secondContinuation });

        ofSource.Select(static run => run.Id).ShouldBe([firstContinuation]);
        ofFirst.Select(static run => run.Id).ShouldBe([secondContinuation]);
        ofLast.ShouldBeEmpty();
    }

    /// <summary>The forward walk does not cross a tenant boundary.</summary>
    [Fact]
    public async Task Query_by_continuation_does_not_return_another_tenants_run()
    {
        var sourceRunId = TraconId.NewId();
        var continuationRunId = TraconId.NewId();

        AmbientTenant.TenantId = TenantA;
        await Store.StartRunAsync(TestData.Run(sourceRunId));
        await Store.StartRunAsync(TestData.Run(continuationRunId) with { ContinuedFromRunId = sourceRunId });

        (await Store.QueryRunsAsync(new RunQuery { ContinuedFromRunId = sourceRunId }))
            .Select(static run => run.Id).ShouldBe([continuationRunId]);

        AmbientTenant.TenantId = TenantB;

        (await Store.QueryRunsAsync(new RunQuery { ContinuedFromRunId = sourceRunId })).ShouldBeEmpty();
        (await Store.QueryRunsAsync(new RunQuery { ContinuedFromRunId = sourceRunId, TenantId = TenantB })).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_run_without_attribution_reads_back_as_null_not_as_an_empty_map()
    {
        // The default behaviour of an application that registers no
        // IRunAttributionContext. An empty dictionary would make "no labels" and
        // "labels were considered and there were none" indistinguishable.
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        var record = await Store.GetRunAsync(runId);

        record.ShouldNotBeNull();
        record.UserId.ShouldBeNull();
        record.Labels.ShouldBeNull();
    }

    [Fact]
    public async Task A_second_start_without_attribution_does_not_erase_the_first_one()
    {
        // 🚨 The queued-run path: the placeholder row is written inside the HTTP
        // request where the user IS known, then rewritten by a background worker
        // where it is NOT. A plain overwrite would erase it.
        var runId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(runId) with
        {
            Status = RunStatus.Queued,
            UserId = "user-1",
            Labels = new Dictionary<string, string>(StringComparer.Ordinal) { ["team"] = "payments" },
        });

        await Store.StartRunAsync(TestData.Run(runId));

        var record = await Store.GetRunAsync(runId);

        record.ShouldNotBeNull();
        record.UserId.ShouldBe("user-1");
        record.Labels.ShouldNotBeNull();
        record.Labels["team"].ShouldBe("payments");
    }

    [Fact]
    public async Task Query_filters_by_user()
    {
        await Store.StartRunAsync(TestData.Run(TraconId.NewId()) with { UserId = "ada" });
        await Store.StartRunAsync(TestData.Run(TraconId.NewId()) with { UserId = "grace" });
        await Store.StartRunAsync(TestData.Run(TraconId.NewId()));

        var records = await Store.QueryRunsAsync(new RunQuery { UserId = "ada" });

        records.Count.ShouldBe(1);
        records[0].UserId.ShouldBe("ada");
    }

    [Fact]
    public async Task Users_that_differ_only_in_letter_case_are_two_users()
    {
        // 🚨 A user is an opaque identity an identity provider hands out, and providers keep letter case. A store that
        // compares users the way its database compares text lists the runs of "Alice" for "alice", and the user
        // breakdown counts the two as one person. The filter, the statistics and the breakdown must not depend on
        // the engine.
        await CompleteRunWithAttributionAsync("Alice", labels: null, totalTokens: 10, failed: false);
        await CompleteRunWithAttributionAsync("alice", labels: null, totalTokens: 20, failed: false);

        foreach (var (user, tokens) in new[] { ("Alice", 10L), ("alice", 20L) })
        {
            (await Store.QueryRunsAsync(new RunQuery { UserId = user }))
                .ShouldHaveSingleItem().UserId.ShouldBe(user, "the user comes back in the spelling it was written in");

            var narrowed = await Store.GetStatisticsAsync(new RunStatisticsQuery { UserId = user });

            narrowed.TotalRuns.ShouldBe(1);
            narrowed.TotalTokens.ShouldBe(tokens);
        }

        var statistics = await Store.GetStatisticsAsync(new RunStatisticsQuery());

        statistics.TotalRuns.ShouldBe(2);
        statistics.ByUser.Select(static user => user.UserId).Order(StringComparer.Ordinal).ShouldBe(["Alice", "alice"]);
        statistics.ByUser.ShouldAllBe(static user => user.TotalRuns == 1);
    }

    [Fact]
    public async Task Experiment_results_of_variants_that_differ_only_in_case_are_listed_apart()
    {
        // 🚨 The name of a variant is chosen by whoever defines the experiment. A store that groups the arms by the
        // comparison its database applies to text reports "A" and "a" as one arm, and a canary decision then reads
        // the numbers of both as the numbers of one.
        var experimentId = TraconId.NewId();

        foreach (var variant in new[] { "A", "a" })
        {
            var runId = TraconId.NewId();

            await Store.StartRunAsync(TestData.Run(runId) with { ExperimentId = experimentId, Variant = variant });
            await Store.CompleteRunAsync(new RunCompletion
            {
                RunId = runId,
                Status = RunStatus.Completed,
                CompletedAt = DateTimeOffset.UtcNow,
                Usage = new RunUsage { TotalTokens = 10 },
            });
        }

        var arms = await Store.GetExperimentResultsAsync(new ExperimentResultsQuery { ExperimentId = experimentId });

        arms.Select(static arm => arm.Variant).Order(StringComparer.Ordinal).ShouldBe(["A", "a"]);
        arms.ShouldAllBe(static arm => arm.TotalRuns == 1);
    }

    [Fact]
    public async Task Query_filters_by_a_label_key_and_value_together()
    {
        // 🚨 The key alone is not the filter: asking for team=payments must not
        // return team=billing.
        await Store.StartRunAsync(TestData.Run(TraconId.NewId()) with
        {
            Labels = new Dictionary<string, string>(StringComparer.Ordinal) { ["team"] = "payments" },
        });

        await Store.StartRunAsync(TestData.Run(TraconId.NewId()) with
        {
            Labels = new Dictionary<string, string>(StringComparer.Ordinal) { ["team"] = "billing" },
        });

        await Store.StartRunAsync(TestData.Run(TraconId.NewId()));

        var records = await Store.QueryRunsAsync(new RunQuery { Labels = [new RunLabelFilter { Key = "team", Values = ["payments"] }] });

        records.Count.ShouldBe(1);
        records[0].Labels!["team"].ShouldBe("payments");
    }

    [Fact]
    public async Task A_label_key_without_a_value_matches_any_value_of_that_key()
    {
        await Store.StartRunAsync(TestData.Run(TraconId.NewId()) with
        {
            Labels = new Dictionary<string, string>(StringComparer.Ordinal) { ["team"] = "payments" },
        });

        await Store.StartRunAsync(TestData.Run(TraconId.NewId()) with
        {
            Labels = new Dictionary<string, string>(StringComparer.Ordinal) { ["team"] = "billing" },
        });

        await Store.StartRunAsync(TestData.Run(TraconId.NewId()) with
        {
            Labels = new Dictionary<string, string>(StringComparer.Ordinal) { ["env"] = "prod" },
        });

        var records = await Store.QueryRunsAsync(new RunQuery { Labels = [new RunLabelFilter { Key = "team" }] });

        records.Count.ShouldBe(2);
    }

    [Fact]
    public async Task The_token_breakdown_round_trips_and_stays_null_when_it_was_never_reported()
    {
        var withBreakdown = TraconId.NewId();
        var withoutBreakdown = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(withBreakdown));
        await Store.StartRunAsync(TestData.Run(withoutBreakdown));

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = withBreakdown,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage
            {
                InputTokens = 100,
                OutputTokens = 50,
                TotalTokens = 150,
                CachedInputTokens = 40,
                ReasoningTokens = 30,
                AudioInputTokens = 20,
                AudioOutputTokens = 10,
            },
        });

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = withoutBreakdown,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage { InputTokens = 100, OutputTokens = 50, TotalTokens = 150 },
        });

        var reported = (await Store.GetRunAsync(withBreakdown))!.Usage.ShouldNotBeNull();
        reported.CachedInputTokens.ShouldBe(40);
        reported.ReasoningTokens.ShouldBe(30);
        reported.AudioInputTokens.ShouldBe(20);
        reported.AudioOutputTokens.ShouldBe(10);

        // 🚨 The load-bearing half: NOT reported must read back as null, never 0.
        var silent = (await Store.GetRunAsync(withoutBreakdown))!.Usage.ShouldNotBeNull();
        silent.CachedInputTokens.ShouldBeNull();
        silent.ReasoningTokens.ShouldBeNull();
        silent.AudioInputTokens.ShouldBeNull();
        silent.AudioOutputTokens.ShouldBeNull();
    }

    [Fact]
    public async Task A_run_that_reports_only_a_cache_count_still_produces_a_usage_record()
    {
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage { CachedInputTokens = 0 },
        });

        var usage = (await Store.GetRunAsync(runId))!.Usage.ShouldNotBeNull();
        usage.CachedInputTokens.ShouldBe(0);
        usage.InputTokens.ShouldBeNull();
    }

    [Fact]
    public async Task The_cache_charge_round_trips_and_counts_toward_the_total()
    {
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId) with { ModelId = "m" });

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage { InputTokens = 100, OutputTokens = 50, TotalTokens = 150 },
            Cost = new RunCost
            {
                InputCost = 1m,
                OutputCost = 2m,
                CachedInputCost = 0.5m,
                Currency = "USD",
                Source = PricingSource.Catalog,
            },
        });

        var record = await Store.GetRunAsync(runId);

        record.ShouldNotBeNull();
        record.Cost.ShouldNotBeNull();
        record.Cost.CachedInputCost.ShouldBe(0.5m);

        // 🚨 The tree total must include the cache charge as a THIRD addend.
        // Omitting it under-reports every tree that hit the prompt cache.
        record.TreeCost.ShouldNotBeNull();
        record.TreeCost.CachedInputCost.ShouldBe(0.5m);

        var statistics = await Store.GetStatisticsAsync(new RunStatisticsQuery());
        statistics.TotalCost.ShouldBe(3.5m);
    }

    [Fact]
    public async Task The_cache_write_counters_round_trip_and_stay_null_when_they_were_never_reported()
    {
        // The written tokens are INSIDE input_tokens, reported beside them.
        var written = TraconId.NewId();
        var silent = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(written));
        await Store.StartRunAsync(TestData.Run(silent));

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = written,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage
            {
                InputTokens = 1_000,
                OutputTokens = 50,
                TotalTokens = 1_050,
                CacheWriteInputTokens = 600,
                CacheWriteLongInputTokens = 300,
            },
        });

        // An old-shaped row: every column added by this feature is NULL, as on a row written before it.
        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = silent,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage { InputTokens = 100, OutputTokens = 50, TotalTokens = 150, CachedInputTokens = 10 },
            Cost = new RunCost { InputCost = 1m, OutputCost = 2m, CachedInputCost = 0.5m, Currency = "USD", Source = PricingSource.Catalog },
        });

        var reported = (await Store.GetRunAsync(written))!.Usage.ShouldNotBeNull();
        reported.CacheWriteInputTokens.ShouldBe(600);
        reported.CacheWriteLongInputTokens.ShouldBe(300);
        reported.InputTokens.ShouldBe(1_000);

        // 🚨 NOT reported must read back as null, never 0 -- and must not break the listing that carries it.
        var rows = await Store.QueryRunsAsync(new RunQuery());
        rows.Count.ShouldBe(2);

        var old = rows.Single(row => row.Id == silent);
        old.Usage.ShouldNotBeNull().CacheWriteInputTokens.ShouldBeNull();
        old.Usage.CacheWriteLongInputTokens.ShouldBeNull();
        old.TreeUsage.ShouldNotBeNull().CacheWriteInputTokens.ShouldBeNull();
        old.Cost.ShouldNotBeNull().CacheWriteCost.ShouldBeNull();
        old.Cost.CacheWritePricePerMillionTokens.ShouldBeNull();
        old.Cost.CacheWriteLongPricePerMillionTokens.ShouldBeNull();
        old.TreeCost.ShouldNotBeNull().CacheWriteCost.ShouldBeNull();
        old.Cost.Total().ShouldBe(3.5m);
    }

    [Fact]
    public async Task A_run_that_reports_only_a_cache_write_count_still_produces_a_usage_record()
    {
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage { CacheWriteLongInputTokens = 0 },
        });

        var usage = (await Store.GetRunAsync(runId))!.Usage.ShouldNotBeNull();
        usage.CacheWriteLongInputTokens.ShouldBe(0);
        usage.CacheWriteInputTokens.ShouldBeNull();
        usage.InputTokens.ShouldBeNull();
    }

    [Fact]
    public async Task The_cache_write_charge_round_trips_with_its_unit_prices_and_counts_toward_every_total()
    {
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId) with { ModelId = "m" });

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage
            {
                InputTokens = 1_000_000,
                OutputTokens = 1_000_000,
                TotalTokens = 2_000_000,
                CacheWriteInputTokens = 400_000,
                CacheWriteLongInputTokens = 100_000,
            },
            Cost = new RunCost
            {
                InputCost = 1m,
                OutputCost = 2m,
                CacheWriteCost = 0.75m,
                CacheWritePricePerMillionTokens = 1.25m,
                CacheWriteLongPricePerMillionTokens = 2m,
                Currency = "USD",
                Source = PricingSource.Catalog,
            },
        });

        var record = await Store.GetRunAsync(runId);

        record.ShouldNotBeNull();
        record.Cost.ShouldNotBeNull();
        record.Cost.CacheWriteCost.ShouldBe(0.75m);
        record.Cost.CacheWritePricePerMillionTokens.ShouldBe(1.25m);
        record.Cost.CacheWriteLongPricePerMillionTokens.ShouldBe(2m);

        // The unit prices are RATES, not addends: the total is 1 + 2 + 0.75, never 1 + 2 + 0.75 + 1.25 + 2.
        record.Cost.Total().ShouldBe(3.75m);

        // 🚨 The FOURTH addend of the tree and of the statistics. Omitting it under-reports every
        // tree and window that wrote to the prompt cache.
        record.TreeCost.ShouldNotBeNull();
        record.TreeCost.CacheWriteCost.ShouldBe(0.75m);
        record.TreeCost.Total().ShouldBe(3.75m);

        var statistics = await Store.GetStatisticsAsync(new RunStatisticsQuery());
        statistics.TotalCost.ShouldBe(3.75m);

        // Counted INSIDE the input total; a caller that adds them double counts.
        statistics.InputTokens.ShouldBe(1_000_000);
        statistics.CacheWriteInputTokens.ShouldBe(400_000);
        statistics.CacheWriteLongInputTokens.ShouldBe(100_000);
    }

    [Fact]
    public async Task UpdateRunCostAsync_writes_the_cache_write_charge_and_its_unit_prices()
    {
        // The cost recalculation endpoint rewrites a run's cost from its usage; it carries the fourth term too.
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId) with { ModelId = "m" });

        await Store.UpdateRunCostAsync(
            runId,
            new RunCost
            {
                InputCost = 1m,
                CacheWriteCost = 0.5m,
                CacheWritePricePerMillionTokens = 1.25m,
                CacheWriteLongPricePerMillionTokens = 2m,
                Currency = "USD",
                Source = PricingSource.Catalog,
            },
            tenantId: null);

        var cost = (await Store.GetRunAsync(runId))!.Cost.ShouldNotBeNull();

        cost.CacheWriteCost.ShouldBe(0.5m);
        cost.CacheWritePricePerMillionTokens.ShouldBe(1.25m);
        cost.CacheWriteLongPricePerMillionTokens.ShouldBe(2m);
        cost.Total().ShouldBe(1.5m);
    }

    [Fact]
    public async Task Every_decimal_a_run_holds_reads_back_digit_for_digit()
    {
        // Amounts at the edge of numeric(20,10) and amounts a binary double cannot hold:
        // a column that passed through a double on the way in or out changes the last
        // digits (999999999.999999 read back as 999999999.99999905). Every one of the
        // nine cost and price columns and the non-token amount is checked on its own, with
        // a value no other field shares, so a field read from its neighbour's column fails.
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId) with { ModelId = "m" });

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage { InputTokens = 1, OutputTokens = 1, TotalTokens = 2 },
            Cost = new RunCost
            {
                InputCost = 1234567890.1234567891m,
                InputPricePerMillionTokens = 0.0000000001m,
                OutputCost = 0.0008977361m,
                OutputPricePerMillionTokens = 3.3333333333m,
                CachedInputCost = 999999999.999999m,
                CachedInputPricePerMillionTokens = 0.1000000001m,
                CacheWriteCost = 0.1234567892m,
                CacheWritePricePerMillionTokens = 1234567.1234567893m,
                CacheWriteLongPricePerMillionTokens = 2.0000000004m,
                Currency = "USD",
                Source = PricingSource.Catalog,
            },
            NonTokenCost = new RunNonTokenCost { Amount = 0.0000123457m, Currency = "USD", UnsummedItemCount = 0 },
        });

        var record = await Store.GetRunAsync(runId);

        record.ShouldNotBeNull();

        var cost = record.Cost.ShouldNotBeNull();
        cost.InputCost.ShouldBe(1234567890.1234567891m);
        cost.InputPricePerMillionTokens.ShouldBe(0.0000000001m);
        cost.OutputCost.ShouldBe(0.0008977361m);
        cost.OutputPricePerMillionTokens.ShouldBe(3.3333333333m);
        cost.CachedInputCost.ShouldBe(999999999.999999m);
        cost.CachedInputPricePerMillionTokens.ShouldBe(0.1000000001m);
        cost.CacheWriteCost.ShouldBe(0.1234567892m);
        cost.CacheWritePricePerMillionTokens.ShouldBe(1234567.1234567893m);
        cost.CacheWriteLongPricePerMillionTokens.ShouldBe(2.0000000004m);
        record.NonTokenCost.ShouldNotBeNull().Amount.ShouldBe(0.0000123457m);
    }

    [Fact]
    public async Task Every_cost_total_is_the_exact_sum_of_its_terms()
    {
        // Four terms on three runs, chosen so that adding them as binary doubles is wrong in
        // the last digits (0.1 + 0.2, 6765.18 + 99.99 + 0.0008977361). The expected sum is
        // written out term by term here and is the oracle; RunCost.Total() is not used for it.
        // One test, every total, all four stores: the summary, the breakdown by model, user
        // and label, the time series, the experiment arm and the tree.
        var experimentId = TraconId.NewId();
        var rootId = TraconId.NewId();
        var firstChildId = TraconId.NewId();
        var secondChildId = TraconId.NewId();
        var startedAt = DateTimeOffset.UtcNow;
        var labels = new Dictionary<string, string>(StringComparer.Ordinal) { ["team"] = "payments" };

        foreach (var (runId, parentId) in new (Guid, Guid?)[] { (rootId, null), (firstChildId, rootId), (secondChildId, rootId) })
        {
            await Store.StartRunAsync(TestData.Run(runId) with
            {
                ModelId = "m",
                StartedAt = startedAt,
                ExperimentId = experimentId,
                Variant = "a",
                UserId = "user-1",
                Labels = labels,
                ParentRunId = parentId,
                RootRunId = parentId is null ? null : rootId,
                Depth = parentId is null ? 0 : 1,
            });
        }

        await CompleteWithCostAsync(rootId, input: 0.1m, output: 0.2m, cached: 0.0008977361m, cacheWrite: 6765.18m);
        await CompleteWithCostAsync(firstChildId, input: 99.99m, output: 0.7m, cached: 0.1m, cacheWrite: 0.0000000001m);
        await CompleteWithCostAsync(secondChildId, input: 0.3333333333m, output: 0.6666666667m, cached: 999999999.999999m, cacheWrite: 0.5m);

        var input = 0.1m + 99.99m + 0.3333333333m;
        var output = 0.2m + 0.7m + 0.6666666667m;
        var cached = 0.0008977361m + 0.1m + 999999999.999999m;
        var cacheWrite = 6765.18m + 0.0000000001m + 0.5m;
        var expected = input + output + cached + cacheWrite;

        var statistics = await Store.GetStatisticsAsync(new RunStatisticsQuery());

        statistics.TotalCost.ShouldBe(expected);
        statistics.ByModel.ShouldHaveSingleItem().TotalCost.ShouldBe(expected);
        statistics.ByUser.ShouldHaveSingleItem().TotalCost.ShouldBe(expected);
        statistics.ByLabel.ShouldHaveSingleItem().TotalCost.ShouldBe(expected);

        var points = await Store.GetTimeSeriesAsync(new RunTimeSeriesQuery
        {
            From = startedAt.AddHours(-1),
            To = startedAt.AddHours(1),
            Bucket = TimeSeriesBucket.Hour,
        });

        points.Sum(static point => point.Cost ?? 0m).ShouldBe(expected);

        var results = await Store.GetExperimentResultsAsync(new ExperimentResultsQuery { ExperimentId = experimentId });

        results.ShouldHaveSingleItem().TotalCost.ShouldBe(expected);

        var root = await Store.GetRunAsync(rootId);

        root.ShouldNotBeNull();

        var tree = root.TreeCost.ShouldNotBeNull();
        tree.InputCost.ShouldBe(input);
        tree.OutputCost.ShouldBe(output);
        tree.CachedInputCost.ShouldBe(cached);
        tree.CacheWriteCost.ShouldBe(cacheWrite);
        tree.Total().ShouldBe(expected);
    }

    [Fact]
    public async Task The_non_token_cost_of_a_tree_is_the_exact_sum_of_its_amounts()
    {
        // The amounts a run reports beyond tokens are summed up the tree too, and the sum must not go through a binary double:
        // 0.1 + 0.2 and 6765.18 + 0.0008977361 are wrong in the last digits that way. The expected sum is written out term by
        // term and is the oracle.
        var rootId = TraconId.NewId();
        var firstChildId = TraconId.NewId();
        var secondChildId = TraconId.NewId();
        var thirdChildId = TraconId.NewId();

        foreach (var (runId, parentId) in new (Guid, Guid?)[]
                 {
                     (rootId, null), (firstChildId, rootId), (secondChildId, rootId), (thirdChildId, rootId),
                 })
        {
            await Store.StartRunAsync(TestData.Run(runId) with
            {
                ParentRunId = parentId,
                RootRunId = parentId is null ? null : rootId,
                Depth = parentId is null ? 0 : 1,
            });
        }

        await CompleteWithNonTokenCostAsync(rootId, NonTokenAmount(0.1m));
        await CompleteWithNonTokenCostAsync(firstChildId, NonTokenAmount(0.2m));
        await CompleteWithNonTokenCostAsync(secondChildId, NonTokenAmount(0.0008977361m));
        await CompleteWithNonTokenCostAsync(thirdChildId, NonTokenAmount(6765.18m));

        var expected = 0.1m + 0.2m + 0.0008977361m + 6765.18m;

        var root = await Store.GetRunAsync(rootId);

        root.ShouldNotBeNull();
        root.NonTokenCost.ShouldNotBeNull().Amount.ShouldBe(0.1m);

        var tree = root.TreeNonTokenCost.ShouldNotBeNull();
        tree.Amount.ShouldBe(expected);
        tree.CurrencyCount.ShouldBe(1);
    }

    private static RunNonTokenCost NonTokenAmount(decimal amount)
        => new() { Amount = amount, Currency = "USD", UnsummedItemCount = 0 };

    [Fact]
    public async Task Applied_unit_prices_round_trip_and_do_not_enter_the_total()
    {
        // The price snapshot carries the RATE that produced
        // each cost term, not just the amount. the rule extends to these
        // three fields: they are never summed into RunCost.Total().
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId) with { ModelId = "m" });

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage { InputTokens = 1_000_000, OutputTokens = 1_000_000, CachedInputTokens = 0, TotalTokens = 2_000_000 },
            Cost = new RunCost
            {
                InputCost = 1m,
                InputPricePerMillionTokens = 1m,
                OutputCost = 2m,
                OutputPricePerMillionTokens = 2m,
                CachedInputCost = 0m,
                CachedInputPricePerMillionTokens = 0.1m,
                Currency = "USD",
                Source = PricingSource.Catalog,
            },
        });

        var record = await Store.GetRunAsync(runId);

        record.ShouldNotBeNull();
        record.Cost.ShouldNotBeNull();
        record.Cost.InputPricePerMillionTokens.ShouldBe(1m);
        record.Cost.OutputPricePerMillionTokens.ShouldBe(2m);
        record.Cost.CachedInputPricePerMillionTokens.ShouldBe(0.1m);

        // The rates are NOT addends: the total is still input + output + cache
        // COST (1 + 2 + 0), never the sum that also folds in the rates.
        record.Cost.Total().ShouldBe(3m);
    }

    [Fact]
    public async Task Unit_prices_stay_null_when_the_model_price_is_unknown()
    {
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId) with { ModelId = "m" });

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage { InputTokens = 100, OutputTokens = 50, TotalTokens = 150 },
            Cost = new RunCost { Source = PricingSource.Unknown },
        });

        var record = await Store.GetRunAsync(runId);

        record.ShouldNotBeNull();
        record.Cost.ShouldNotBeNull();
        record.Cost.InputPricePerMillionTokens.ShouldBeNull();
        record.Cost.OutputPricePerMillionTokens.ShouldBeNull();
        record.Cost.CachedInputPricePerMillionTokens.ShouldBeNull();
    }

    [Fact]
    public async Task Statistics_break_down_by_user()
    {
        await CompleteRunWithAttributionAsync("ada", labels: null, totalTokens: 10, failed: false);
        await CompleteRunWithAttributionAsync("ada", labels: null, totalTokens: 20, failed: true);
        await CompleteRunWithAttributionAsync("grace", labels: null, totalTokens: 5, failed: false);
        await CompleteRunWithAttributionAsync(userId: null, labels: null, totalTokens: 7, failed: false);

        var statistics = await Store.GetStatisticsAsync(new RunStatisticsQuery());

        // Runs with no user stay OUT of the breakdown but stay IN the totals.
        statistics.TotalRuns.ShouldBe(4);
        statistics.TotalTokens.ShouldBe(42);

        statistics.ByUser.Count.ShouldBe(2);

        var ada = statistics.ByUser.Single(user => string.Equals(user.UserId, "ada", StringComparison.Ordinal));
        ada.TotalRuns.ShouldBe(2);
        ada.FailedRuns.ShouldBe(1);
        ada.TotalTokens.ShouldBe(30);
    }

    [Fact]
    public async Task Statistics_break_down_by_label_and_the_rows_do_not_partition_the_runs()
    {
        // 🚨 One run carrying two labels contributes to TWO rows. The rows
        // therefore do NOT sum to TotalRuns, unlike every other breakdown.
        await CompleteRunWithAttributionAsync(
            userId: null,
            labels: new Dictionary<string, string>(StringComparer.Ordinal) { ["team"] = "payments", ["env"] = "prod" },
            totalTokens: 10,
            failed: false);

        await CompleteRunWithAttributionAsync(
            userId: null,
            labels: new Dictionary<string, string>(StringComparer.Ordinal) { ["team"] = "payments" },
            totalTokens: 20,
            failed: true);

        var statistics = await Store.GetStatisticsAsync(new RunStatisticsQuery());

        statistics.TotalRuns.ShouldBe(2);
        statistics.ByLabel.Count.ShouldBe(2);

        var team = statistics.ByLabel.Single(label =>
            string.Equals(label.Key, "team", StringComparison.Ordinal));

        team.Value.ShouldBe("payments");
        team.TotalRuns.ShouldBe(2);
        team.FailedRuns.ShouldBe(1);
        team.TotalTokens.ShouldBe(30);

        statistics.ByLabel.Sum(static label => label.TotalRuns).ShouldBeGreaterThan(statistics.TotalRuns);
    }

    [Fact]
    public async Task Statistics_narrow_to_one_user_when_asked()
    {
        await CompleteRunWithAttributionAsync("ada", labels: null, totalTokens: 10, failed: false);
        await CompleteRunWithAttributionAsync("grace", labels: null, totalTokens: 20, failed: false);

        var statistics = await Store.GetStatisticsAsync(new RunStatisticsQuery { UserId = "ada" });

        statistics.TotalRuns.ShouldBe(1);
        statistics.TotalTokens.ShouldBe(10);
        statistics.ByUser.ShouldHaveSingleItem().UserId.ShouldBe("ada");
    }

    [Fact]
    public async Task Statistics_narrow_to_one_label_when_asked()
    {
        await CompleteRunWithAttributionAsync(
            userId: null,
            labels: new Dictionary<string, string>(StringComparer.Ordinal) { ["team"] = "payments" },
            totalTokens: 10,
            failed: false);

        await CompleteRunWithAttributionAsync(
            userId: null,
            labels: new Dictionary<string, string>(StringComparer.Ordinal) { ["team"] = "billing" },
            totalTokens: 20,
            failed: false);

        var statistics = await Store.GetStatisticsAsync(
            new RunStatisticsQuery { LabelKey = "team", LabelValue = "payments" });

        statistics.TotalRuns.ShouldBe(1);
        statistics.TotalTokens.ShouldBe(10);
    }

    [Fact]
    public async Task Statistics_total_the_token_breakdown_beside_the_input_and_output_totals()
    {
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage
            {
                InputTokens = 100,
                OutputTokens = 50,
                TotalTokens = 150,
                CachedInputTokens = 40,
                ReasoningTokens = 30,
            },
        });

        var statistics = await Store.GetStatisticsAsync(new RunStatisticsQuery());

        statistics.InputTokens.ShouldBe(100);
        statistics.OutputTokens.ShouldBe(50);

        // Counted INSIDE the two totals above; a caller that adds them double counts.
        statistics.CachedInputTokens.ShouldBe(40);
        statistics.ReasoningTokens.ShouldBe(30);
    }

    [Fact]
    public async Task Statistics_total_the_cache_writes_of_every_run_beside_the_input_total()
    {
        var first = TraconId.NewId();
        var second = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(first));
        await Store.StartRunAsync(TestData.Run(second));

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = first,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage { InputTokens = 100, OutputTokens = 5, TotalTokens = 105, CacheWriteInputTokens = 60, CacheWriteLongInputTokens = 10 },
        });

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = second,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage { InputTokens = 50, OutputTokens = 5, TotalTokens = 55, CacheWriteInputTokens = 20 },
        });

        var statistics = await Store.GetStatisticsAsync(new RunStatisticsQuery());

        statistics.InputTokens.ShouldBe(150);
        statistics.CacheWriteInputTokens.ShouldBe(80);
        statistics.CacheWriteLongInputTokens.ShouldBe(10);
    }

    [Fact]
    public async Task Tree_usage_sums_the_breakdown_across_child_runs()
    {
        // 🚨 The lesson applied to four new fields at once: a field can
        // be added to the record, written to the row, read back correctly, and
        // STILL be dropped by the tree aggregation. This is the only test that
        // looks at that specific seam.
        var rootId = TraconId.NewId();
        var childId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(rootId));
        await Store.StartRunAsync(TestData.Run(childId) with
        {
            ParentRunId = rootId,
            RootRunId = rootId,
            Depth = 1,
        });

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = rootId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage
            {
                InputTokens = 100,
                OutputTokens = 50,
                TotalTokens = 150,
                CachedInputTokens = 40,
                ReasoningTokens = 5,
            },
        });

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = childId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage
            {
                InputTokens = 10,
                OutputTokens = 5,
                TotalTokens = 15,
                CachedInputTokens = 3,
            },
        });

        var root = await Store.GetRunAsync(rootId);

        root.ShouldNotBeNull();
        root.ChildRunCount.ShouldBe(1);

        root.TreeUsage.ShouldNotBeNull();
        root.TreeUsage.InputTokens.ShouldBe(110);
        root.TreeUsage.CachedInputTokens.ShouldBe(43);

        // Only the root reported reasoning tokens; a child reporting none must
        // not reset the tree total to null.
        root.TreeUsage.ReasoningTokens.ShouldBe(5);

        // Neither run reported audio, so the tree must say "not measured".
        root.TreeUsage.AudioInputTokens.ShouldBeNull();
        root.TreeUsage.AudioOutputTokens.ShouldBeNull();
    }

    [Fact]
    public async Task Tree_usage_sums_both_cache_write_classes_across_the_runs_of_the_tree()
    {
        // Each class is reported by some runs of the tree and not by others: the root reports both, the
        // first child only the short class, the second child only the long class. A class that is
        // missing from the aggregation, a run left out of it, or a run that reported nothing for the
        // class resetting the sum to null each give a different total.
        var rootId = TraconId.NewId();
        var firstChildId = TraconId.NewId();
        var secondChildId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(rootId));
        await Store.StartRunAsync(TestData.Run(firstChildId) with { ParentRunId = rootId, RootRunId = rootId, Depth = 1 });
        await Store.StartRunAsync(TestData.Run(secondChildId) with { ParentRunId = rootId, RootRunId = rootId, Depth = 1 });

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = rootId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage
            {
                InputTokens = 100,
                OutputTokens = 50,
                TotalTokens = 150,
                CacheWriteInputTokens = 60,
                CacheWriteLongInputTokens = 20,
            },
        });

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = firstChildId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage { InputTokens = 10, OutputTokens = 5, TotalTokens = 15, CacheWriteInputTokens = 7 },
        });

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = secondChildId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage { InputTokens = 5, OutputTokens = 2, TotalTokens = 7, CacheWriteLongInputTokens = 5 },
        });

        var root = await Store.GetRunAsync(rootId);

        root.ShouldNotBeNull();
        root.TreeUsage.ShouldNotBeNull();

        // Counted INSIDE the input total, never added to it.
        root.TreeUsage.InputTokens.ShouldBe(115);
        root.TreeUsage.CacheWriteInputTokens.ShouldBe(67);
        root.TreeUsage.CacheWriteLongInputTokens.ShouldBe(25);
    }

    [Fact]
    public async Task Tree_usage_keeps_a_cache_write_class_nobody_in_the_tree_reported_null()
    {
        var rootId = TraconId.NewId();
        var childId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(rootId));
        await Store.StartRunAsync(TestData.Run(childId) with { ParentRunId = rootId, RootRunId = rootId, Depth = 1 });

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = rootId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage { InputTokens = 100, OutputTokens = 50, TotalTokens = 150, CacheWriteInputTokens = 60 },
        });

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = childId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage { InputTokens = 10, OutputTokens = 5, TotalTokens = 15, CacheWriteInputTokens = 7 },
        });

        var root = await Store.GetRunAsync(rootId);

        root.ShouldNotBeNull();
        root.TreeUsage.ShouldNotBeNull();
        root.TreeUsage.CacheWriteInputTokens.ShouldBe(67);

        // Nobody in the tree reported a long-lived write: "not measured", not "measured zero".
        root.TreeUsage.CacheWriteLongInputTokens.ShouldBeNull();
    }

    [Fact]
    public async Task Tree_cost_adds_the_cache_write_charge_of_every_run_in_the_tree()
    {
        var rootId = TraconId.NewId();
        var childId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(rootId) with { ModelId = "m" });
        await Store.StartRunAsync(TestData.Run(childId) with { ModelId = "m", ParentRunId = rootId, RootRunId = rootId, Depth = 1 });

        await CompleteWithCostAsync(rootId, input: 1m, output: 2m, cached: 0.5m, cacheWrite: 0.25m);
        await CompleteWithCostAsync(childId, input: 0.25m, output: 0.25m, cached: 0.25m, cacheWrite: 0.5m);

        var root = await Store.GetRunAsync(rootId);

        root.ShouldNotBeNull();
        root.TreeCost.ShouldNotBeNull();

        // 🚨 The fourth addend. Its absence would silently under-report the tree.
        root.TreeCost.CacheWriteCost.ShouldBe(0.75m);
        root.TreeCost.Total().ShouldBe(1.25m + 2.25m + 0.75m + 0.75m);
        root.Cost!.Total().ShouldBe(3.75m);
    }

    [Fact]
    public async Task Tree_cost_adds_the_cache_charge_of_every_run_in_the_tree()
    {
        var rootId = TraconId.NewId();
        var childId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(rootId) with { ModelId = "m" });
        await Store.StartRunAsync(TestData.Run(childId) with
        {
            ModelId = "m",
            ParentRunId = rootId,
            RootRunId = rootId,
            Depth = 1,
        });

        await CompleteWithCostAsync(rootId, input: 1m, output: 2m, cached: 0.5m);
        await CompleteWithCostAsync(childId, input: 0.25m, output: 0.25m, cached: 0.25m);

        var root = await Store.GetRunAsync(rootId);

        root.ShouldNotBeNull();
        root.TreeCost.ShouldNotBeNull();
        root.TreeCost.InputCost.ShouldBe(1.25m);
        root.TreeCost.OutputCost.ShouldBe(2.25m);

        // 🚨 The third addend. Its absence would silently under-report the tree.
        root.TreeCost.CachedInputCost.ShouldBe(0.75m);
    }

    private async Task CompleteWithCostAsync(Guid runId, decimal input, decimal output, decimal cached, decimal? cacheWrite = null)
        => await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage { InputTokens = 1, OutputTokens = 1, TotalTokens = 2 },
            Cost = new RunCost
            {
                InputCost = input,
                OutputCost = output,
                CachedInputCost = cached,
                CacheWriteCost = cacheWrite,
                Currency = "USD",
                Source = PricingSource.Catalog,
            },
        });

    [Fact]
    public async Task Every_cost_total_includes_the_cache_charge()
    {
        // 🚨 The seam an independent audit found open: `cached_input_cost` had
        // been added to the summary and the tree but NOT to the time series or
        // the experiment results, so the SAME cost answered differently
        // depending on which query — and which store — you asked. One test,
        // every total, all four stores.
        var experimentId = TraconId.NewId();
        var runId = TraconId.NewId();
        var startedAt = DateTimeOffset.UtcNow;

        await Store.StartRunAsync(TestData.Run(runId) with
        {
            ModelId = "m",
            StartedAt = startedAt,
            ExperimentId = experimentId,
            Variant = "a",
        });

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = startedAt.AddSeconds(1),
            Usage = new RunUsage { InputTokens = 10, OutputTokens = 5, TotalTokens = 15 },
            Cost = new RunCost
            {
                InputCost = 1m,
                OutputCost = 2m,
                CachedInputCost = 0.5m,
                CacheWriteCost = 0.25m,
                Currency = "USD",
                Source = PricingSource.Catalog,
            },
        });

        // A two-term sum would answer 3 everywhere below and a three-term one 3.5; the right answer is 3.75.
        const decimal Expected = 3.75m;

        (await Store.GetStatisticsAsync(new RunStatisticsQuery())).TotalCost.ShouldBe(Expected);

        var points = await Store.GetTimeSeriesAsync(new RunTimeSeriesQuery
        {
            From = startedAt.AddHours(-1),
            To = startedAt.AddHours(1),
            Bucket = TimeSeriesBucket.Hour,
        });

        points.Sum(static point => point.Cost ?? 0m).ShouldBe(Expected);

        var results = await Store.GetExperimentResultsAsync(new ExperimentResultsQuery { ExperimentId = experimentId });

        results.ShouldHaveSingleItem().TotalCost.ShouldBe(Expected);

        var record = await Store.GetRunAsync(runId);
        record.ShouldNotBeNull();
        record.Cost!.Total().ShouldBe(Expected);
        record.TreeCost!.Total().ShouldBe(Expected);
    }

    [Fact]
    public async Task No_cost_total_adds_amounts_in_two_currencies()
    {
        // 🚨 Each store added a tree, a statistics window, a time bucket and an experiment
        // arm across currencies and labelled the sum with one of them (the in-memory store
        // took the first, the SQL stores the alphabetically largest): 1 USD and 1 EUR read
        // as "2 USD". The amount is left out instead, and the count says why. One test,
        // every total, all four stores.
        var experimentId = TraconId.NewId();
        var rootId = TraconId.NewId();
        var sameCurrencyChildId = TraconId.NewId();
        var childId = TraconId.NewId();
        var startedAt = DateTimeOffset.UtcNow;

        await Store.StartRunAsync(TestData.Run(rootId) with
        {
            ModelId = "m",
            StartedAt = startedAt,
            ExperimentId = experimentId,
            Variant = "a",
        });

        foreach (var id in (Guid[])[sameCurrencyChildId, childId])
        {
            await Store.StartRunAsync(TestData.Run(id) with
            {
                ModelId = "m",
                StartedAt = startedAt,
                ExperimentId = experimentId,
                Variant = "a",
                ParentRunId = rootId,
                RootRunId = rootId,
                Depth = 1,
            });
        }

        // Letter case is not a second currency: "usd" and "USD" are one.
        await CompleteInCurrencyAsync(rootId, "USD");
        await CompleteInCurrencyAsync(sameCurrencyChildId, "usd");
        await CompleteInCurrencyAsync(childId, "EUR");

        var root = await Store.GetRunAsync(rootId);

        root.ShouldNotBeNull();
        root.TreeCost.ShouldNotBeNull();
        root.TreeCost.InputCost.ShouldBeNull();
        root.TreeCost.OutputCost.ShouldBeNull();
        root.TreeCost.CachedInputCost.ShouldBeNull();
        root.TreeCost.CacheWriteCost.ShouldBeNull();
        root.TreeCost.Currency.ShouldBeNull();
        root.TreeCost.Total().ShouldBeNull();
        root.TreeCost.CurrencyCount.ShouldBe(2);

        root.TreeNonTokenCost.ShouldNotBeNull();
        root.TreeNonTokenCost.Amount.ShouldBeNull();
        root.TreeNonTokenCost.Currency.ShouldBeNull();
        root.TreeNonTokenCost.CurrencyCount.ShouldBe(2);

        // The runs keep their own costs; only the sum across them is left out.
        root.Cost.ShouldNotBeNull().Total().ShouldBe(2m);
        root.NonTokenCost.ShouldNotBeNull().CurrencyCount.ShouldBe(1);
        RunSpend.Total(root.TreeCost, root.TreeNonTokenCost).ShouldBeNull();

        // A single-currency tree keeps its total.
        var child = await Store.GetRunAsync(childId);

        child.ShouldNotBeNull();
        child.TreeCost.ShouldNotBeNull();
        child.TreeCost.Total().ShouldBe(2m);
        string.Equals(child.TreeCost.Currency, "EUR", StringComparison.Ordinal).ShouldBeTrue();
        child.TreeCost.CurrencyCount.ShouldBe(1);
        child.TreeNonTokenCost.ShouldNotBeNull().Amount.ShouldBe(0.5m);
        child.TreeNonTokenCost.CurrencyCount.ShouldBe(1);

        var statistics = await Store.GetStatisticsAsync(new RunStatisticsQuery());

        statistics.TotalCost.ShouldBeNull();
        statistics.Currency.ShouldBeNull();
        statistics.CurrencyCount.ShouldBe(2);

        // A breakdown carries no currency of its own: it cannot say which one its sum is in.
        statistics.ByModel.ShouldHaveSingleItem().TotalCost.ShouldBeNull();

        var points = await Store.GetTimeSeriesAsync(new RunTimeSeriesQuery
        {
            From = startedAt.AddHours(-1),
            To = startedAt.AddHours(1),
            Bucket = TimeSeriesBucket.Hour,
        });

        points.ShouldAllBe(static point => point.Cost == null && point.CurrencyCount == 2);

        var arm = (await Store.GetExperimentResultsAsync(new ExperimentResultsQuery { ExperimentId = experimentId }))
            .ShouldHaveSingleItem();

        arm.TotalCost.ShouldBeNull();
        arm.Currency.ShouldBeNull();
        arm.CurrencyCount.ShouldBe(2);
    }

    private async Task CompleteInCurrencyAsync(Guid runId, string currency)
        => await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage { InputTokens = 1, OutputTokens = 1, TotalTokens = 2 },
            Cost = new RunCost
            {
                InputCost = 1m,
                OutputCost = 0.5m,
                CachedInputCost = 0.25m,
                CacheWriteCost = 0.25m,
                Currency = currency,
                Source = PricingSource.Catalog,
            },
            NonTokenCost = new RunNonTokenCost { Amount = 0.5m, Currency = currency, UnsummedItemCount = 0 },
        });

    [Fact]
    public async Task Non_token_cost_snapshot_round_trips_and_a_run_that_reported_nothing_has_none()
    {
        var reporterId = TraconId.NewId();
        var silentId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(reporterId));
        await Store.StartRunAsync(TestData.Run(silentId));

        await CompleteWithNonTokenCostAsync(
            reporterId,
            new RunNonTokenCost { Amount = 1.2345m, Currency = "USD", IsEstimated = true, UnsummedItemCount = 2 });

        await CompleteWithNonTokenCostAsync(silentId, nonTokenCost: null);

        var reporter = await Store.GetRunAsync(reporterId);

        reporter.ShouldNotBeNull();
        reporter.NonTokenCost.ShouldNotBeNull();
        reporter.NonTokenCost.Amount.ShouldBe(1.2345m);
        reporter.NonTokenCost.Currency.ShouldBe("USD");
        reporter.NonTokenCost.IsEstimated.ShouldBeTrue();
        reporter.NonTokenCost.UnsummedItemCount.ShouldBe(2);

        // 🚨 Nothing reported is NULL, never a zero amount: a zero would claim the run
        // reported items and every one of them was free.
        var silent = await Store.GetRunAsync(silentId);

        silent.ShouldNotBeNull();
        silent.NonTokenCost.ShouldBeNull();
        silent.TreeNonTokenCost.ShouldBeNull();
    }

    [Fact]
    public async Task The_largest_total_a_run_writes_fits_the_snapshot_column()
    {
        // The run never writes a total beyond 9,999,999,999: the snapshot column holds exactly that.
        var runId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(runId));
        await CompleteWithNonTokenCostAsync(
            runId,
            new RunNonTokenCost { Amount = 9_999_999_999.5m, Currency = new string('c', 16), UnsummedItemCount = int.MaxValue });

        var record = await Store.GetRunAsync(runId);

        record.ShouldNotBeNull();
        record.NonTokenCost.ShouldNotBeNull();
        record.NonTokenCost.Amount.ShouldBe(9_999_999_999.5m);
        record.NonTokenCost.UnsummedItemCount.ShouldBe(int.MaxValue);
    }

    [Fact]
    public async Task Items_that_carried_no_amount_keep_their_count_and_a_null_amount()
    {
        var runId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(runId));
        await CompleteWithNonTokenCostAsync(runId, new RunNonTokenCost { UnsummedItemCount = 3, Currency = "USD" });

        var record = await Store.GetRunAsync(runId);

        record.ShouldNotBeNull();
        record.NonTokenCost.ShouldNotBeNull();
        record.NonTokenCost.Amount.ShouldBeNull();
        record.NonTokenCost.UnsummedItemCount.ShouldBe(3);
        record.NonTokenCost.IsEstimated.ShouldBeFalse();
    }

    [Fact]
    public async Task Tree_non_token_cost_adds_every_run_in_the_tree_once()
    {
        var rootId = TraconId.NewId();
        var childId = TraconId.NewId();
        var silentChildId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(rootId));
        await Store.StartRunAsync(TestData.Run(childId) with { ParentRunId = rootId, RootRunId = rootId, Depth = 1 });
        await Store.StartRunAsync(TestData.Run(silentChildId) with { ParentRunId = rootId, RootRunId = rootId, Depth = 1 });

        await CompleteWithNonTokenCostAsync(
            rootId,
            new RunNonTokenCost { Amount = 1m, Currency = "USD", UnsummedItemCount = 1 });

        await CompleteWithNonTokenCostAsync(
            childId,
            new RunNonTokenCost { Amount = 0.25m, Currency = "USD", IsEstimated = true, UnsummedItemCount = 2 });

        await CompleteWithNonTokenCostAsync(silentChildId, nonTokenCost: null);

        var root = await Store.GetRunAsync(rootId);

        root.ShouldNotBeNull();

        // The run's own share is its own row alone ...
        root.NonTokenCost.ShouldNotBeNull();
        root.NonTokenCost.Amount.ShouldBe(1m);
        root.NonTokenCost.IsEstimated.ShouldBeFalse();

        // ... and the tree is that share plus the descendants', counted once.
        root.TreeNonTokenCost.ShouldNotBeNull();
        root.TreeNonTokenCost.Amount.ShouldBe(1.25m);
        root.TreeNonTokenCost.Currency.ShouldBe("USD");
        root.TreeNonTokenCost.IsEstimated.ShouldBeTrue();
        root.TreeNonTokenCost.UnsummedItemCount.ShouldBe(3);

        var child = await Store.GetRunAsync(childId);

        child.ShouldNotBeNull();
        child.TreeNonTokenCost.ShouldNotBeNull();
        child.TreeNonTokenCost.Amount.ShouldBe(0.25m);
    }

    [Fact]
    public async Task A_tree_in_which_only_a_child_reported_still_has_a_tree_total()
    {
        var rootId = TraconId.NewId();
        var childId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(rootId));
        await Store.StartRunAsync(TestData.Run(childId) with { ParentRunId = rootId, RootRunId = rootId, Depth = 1 });

        await CompleteWithNonTokenCostAsync(rootId, nonTokenCost: null);
        await CompleteWithNonTokenCostAsync(childId, new RunNonTokenCost { Amount = 2m, Currency = "USD" });

        var root = await Store.GetRunAsync(rootId);

        root.ShouldNotBeNull();
        root.NonTokenCost.ShouldBeNull();
        root.TreeNonTokenCost.ShouldNotBeNull();
        root.TreeNonTokenCost.Amount.ShouldBe(2m);
        root.TreeNonTokenCost.UnsummedItemCount.ShouldBe(0);
    }

    [Fact]
    public async Task Non_token_cost_is_a_total_of_its_own_and_never_a_term_of_the_token_cost()
    {
        var runId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(runId) with { ModelId = "m" });

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage { InputTokens = 10, OutputTokens = 5, TotalTokens = 15 },
            Cost = new RunCost
            {
                InputCost = 1m,
                OutputCost = 2m,
                CachedInputCost = 0.5m,
                Currency = "USD",
                Source = PricingSource.Catalog,
            },
            NonTokenCost = new RunNonTokenCost { Amount = 4m, Currency = "USD" },
        });

        var record = await Store.GetRunAsync(runId);

        record.ShouldNotBeNull();

        // The token total does not move ...
        record.Cost!.Total().ShouldBe(3.5m);
        record.TreeCost!.Total().ShouldBe(3.5m);
        (await Store.GetStatisticsAsync(new RunStatisticsQuery())).TotalCost.ShouldBe(3.5m);

        // ... and the one function that adds the two says so.
        RunSpend.Total(record.Cost, record.NonTokenCost).ShouldBe(7.5m);
        RunSpend.Total(record.TreeCost, record.TreeNonTokenCost).ShouldBe(7.5m);
    }

    private async Task CompleteWithNonTokenCostAsync(Guid runId, RunNonTokenCost? nonTokenCost)
        => await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            NonTokenCost = nonTokenCost,
        });

    private async Task CompleteRunWithAttributionAsync(
        string? userId,
        IReadOnlyDictionary<string, string>? labels,
        long totalTokens,
        bool failed)
    {
        var runId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(runId) with { UserId = userId, Labels = labels });

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = failed ? RunStatus.Failed : RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage { TotalTokens = totalTokens },
            Error = failed ? new RunError { Type = "T", Message = "m" } : null,
        });
    }

    [Fact]
    public async Task Query_filters_by_agent_name()
    {
        await Store.StartRunAsync(TestData.Run(TraconId.NewId(), "alpha"));
        await Store.StartRunAsync(TestData.Run(TraconId.NewId(), "beta"));
        await Store.StartRunAsync(TestData.Run(TraconId.NewId(), "alpha"));

        var results = await Store.QueryRunsAsync(new RunQuery { AgentName = "alpha" });

        results.Count.ShouldBe(2);
        results.ShouldAllBe(static run => run.AgentName == "alpha");
    }

    [Fact]
    public async Task Query_filters_by_status()
    {
        var completed = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(completed));
        await Store.StartRunAsync(TestData.Run(TraconId.NewId()));

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = completed,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
        });

        var results = await Store.QueryRunsAsync(new RunQuery { Statuses = [RunStatus.Completed] });

        results.ShouldHaveSingleItem().Id.ShouldBe(completed);
    }

    [Fact]
    public async Task Query_sorts_newest_first()
    {
        var now = DateTimeOffset.UtcNow;

        await Store.StartRunAsync(TestData.Run(TraconId.NewId()) with { StartedAt = now.AddMinutes(-10) });
        await Store.StartRunAsync(TestData.Run(TraconId.NewId()) with { StartedAt = now });
        await Store.StartRunAsync(TestData.Run(TraconId.NewId()) with { StartedAt = now.AddMinutes(-5) });

        var results = await Store.QueryRunsAsync(new RunQuery());

        results.Count.ShouldBe(3);
        results[0].StartedAt.ShouldBe(now, TimeSpan.FromMilliseconds(1));
        results[^1].StartedAt.ShouldBe(now.AddMinutes(-10), TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task Query_applies_paging()
    {
        var now = DateTimeOffset.UtcNow;

        for (var i = 0; i < 5; i++)
        {
            await Store.StartRunAsync(TestData.Run(TraconId.NewId()) with { StartedAt = now.AddMinutes(-i) });
        }

        var page = await Store.QueryRunsAsync(new RunQuery { Skip = 1, Take = 2 });

        page.Count.ShouldBe(2);
        page[0].StartedAt.ShouldBe(now.AddMinutes(-1), TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task Query_filters_by_start_time()
    {
        var now = DateTimeOffset.UtcNow;

        await Store.StartRunAsync(TestData.Run(TraconId.NewId()) with { StartedAt = now.AddMinutes(-30) });
        await Store.StartRunAsync(TestData.Run(TraconId.NewId()) with { StartedAt = now });

        var results = await Store.QueryRunsAsync(new RunQuery { StartedAfter = now.AddMinutes(-10) });

        results.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Query_filters_by_error_type()
    {
        // Before RunQuery.ErrorType was added, this filter was
        // silently ignored and ALL runs were returned.
        var blockedId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(blockedId));
        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = blockedId,
            Status = RunStatus.Failed,
            CompletedAt = DateTimeOffset.UtcNow,
            Error = new RunError { Type = "content_blocked", Message = "blocked" },
        });

        var otherId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(otherId));
        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = otherId,
            Status = RunStatus.Failed,
            CompletedAt = DateTimeOffset.UtcNow,
            Error = new RunError { Type = "upstream_error", Message = "provider error" },
        });

        var results = await Store.QueryRunsAsync(new RunQuery { ErrorType = "content_blocked" });

        results.ShouldHaveSingleItem().Id.ShouldBe(blockedId);
    }

    [Fact]
    public async Task Nonexistent_run_returns_null()
        => (await Store.GetRunAsync(TraconId.NewId())).ShouldBeNull();

    [Fact]
    public async Task Summary_aggregates_statuses_and_tokens()
    {
        await CompleteRunAsync("alpha", RunStatus.Completed, new RunUsage { InputTokens = 10, OutputTokens = 5, TotalTokens = 15 });
        await CompleteRunAsync("alpha", RunStatus.Failed, new RunUsage { InputTokens = 2, OutputTokens = 1, TotalTokens = 3 });
        await CompleteRunAsync("beta", RunStatus.Canceled, usage: null);
        await Store.StartRunAsync(TestData.Run(TraconId.NewId(), "beta"));

        var stats = await Store.GetStatisticsAsync(new RunStatisticsQuery());

        stats.TotalRuns.ShouldBe(4);
        stats.CompletedRuns.ShouldBe(1);
        stats.FailedRuns.ShouldBe(1);
        stats.CanceledRuns.ShouldBe(1);
        stats.RunningRuns.ShouldBe(1);
        stats.InputTokens.ShouldBe(12);
        stats.OutputTokens.ShouldBe(6);
        stats.TotalTokens.ShouldBe(18);
    }

    [Fact]
    public async Task Summary_excludes_eval_runs()
    {
        // Eval case runs are synthetic test calls; they must not pollute
        // normal statistics.
        await CompleteRunAsync("alpha", RunStatus.Completed, usage: null);

        var evalRunId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(evalRunId, "alpha") with { Kind = RunKind.Eval });
        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = evalRunId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage { InputTokens = 1_000, OutputTokens = 1_000, TotalTokens = 2_000 },
        });

        var stats = await Store.GetStatisticsAsync(new RunStatisticsQuery());

        stats.TotalRuns.ShouldBe(1);
        stats.CompletedRuns.ShouldBe(1);
        stats.TotalTokens.ShouldBe(0);
    }

    [Fact]
    public async Task Summary_computes_error_rate_only_over_completed_runs()
    {
        await CompleteRunAsync("alpha", RunStatus.Completed, usage: null);
        await CompleteRunAsync("alpha", RunStatus.Failed, usage: null);

        // A still-running run must not enter the denominator.
        await Store.StartRunAsync(TestData.Run(TraconId.NewId(), "alpha"));

        var stats = await Store.GetStatisticsAsync(new RunStatisticsQuery());

        stats.ErrorRate.ShouldNotBeNull();
        stats.ErrorRate.Value.ShouldBe(0.5, 0.0001);
    }

    [Fact]
    public async Task Summary_returns_no_error_rate_when_no_run_has_completed()
    {
        await Store.StartRunAsync(TestData.Run(TraconId.NewId(), "alpha"));

        (await Store.GetStatisticsAsync(new RunStatisticsQuery())).ErrorRate.ShouldBeNull();
    }

    [Fact]
    public async Task Summary_computes_breakdown_by_error_class()
    {
        // Two different clusters in the same class: "fp-a" occurs twice, "fp-b" occurs once.
        await FailedRunAsync(RunErrorClass.ContentFiltered, "fp-a", "message a");
        await FailedRunAsync(RunErrorClass.ContentFiltered, "fp-a", "message a");
        await FailedRunAsync(RunErrorClass.ContentFiltered, "fp-b", "message b");
        await FailedRunAsync(RunErrorClass.Timeout, "fp-c", "message c");

        var stats = await Store.GetStatisticsAsync(new RunStatisticsQuery());
        var byClass = stats.ByErrorClass.ToDictionary(static entry => entry.Class);

        byClass[RunErrorClass.ContentFiltered].TotalRuns.ShouldBe(3);
        byClass[RunErrorClass.ContentFiltered].TopClusters.Count.ShouldBe(2);

        // The most frequent cluster (fp-a, 2 runs) comes first.
        byClass[RunErrorClass.ContentFiltered].TopClusters[0].Fingerprint.ShouldBe("fp-a");
        byClass[RunErrorClass.ContentFiltered].TopClusters[0].Count.ShouldBe(2);
        byClass[RunErrorClass.ContentFiltered].TopClusters[1].Fingerprint.ShouldBe("fp-b");
        byClass[RunErrorClass.ContentFiltered].TopClusters[1].Count.ShouldBe(1);

        byClass[RunErrorClass.Timeout].TotalRuns.ShouldBe(1);
    }

    [Fact]
    public async Task Summary_returns_at_most_three_failure_clusters_per_class()
    {
        for (var i = 0; i < 5; i++)
        {
            await FailedRunAsync(RunErrorClass.ProviderError, $"fp-{i}", $"message {i}");
        }

        var stats = await Store.GetStatisticsAsync(new RunStatisticsQuery());
        var providerError = stats.ByErrorClass.Single(static entry => entry.Class == RunErrorClass.ProviderError);

        providerError.TotalRuns.ShouldBe(5);
        providerError.TopClusters.Count.ShouldBe(3);
    }

    [Fact]
    public async Task Summary_rows_with_no_error_class_appear_in_the_unknown_bucket()
    {
        // Simulates a row written before the error class was added: Class and
        // Fingerprint are DELIBERATELY empty (historical records are
        // not backfilled). The query must not crash, and the row must appear
        // in the Unknown bucket.
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Failed,
            CompletedAt = DateTimeOffset.UtcNow,
            Error = new RunError { Type = "Tracon.TraconCompilationException", Message = "legacy record" },
        });

        var stats = await Store.GetStatisticsAsync(new RunStatisticsQuery());

        stats.ByErrorClass.ShouldContain(static entry => entry.Class == RunErrorClass.Unknown && entry.TotalRuns == 1);
    }

    [Fact]
    public async Task Summary_sorts_agent_breakdown_by_run_count()
    {
        await CompleteRunAsync("low-usage", RunStatus.Completed, usage: null);
        await CompleteRunAsync("high-usage", RunStatus.Completed, new RunUsage { TotalTokens = 100 });
        await CompleteRunAsync("high-usage", RunStatus.Failed, new RunUsage { TotalTokens = 50 });

        var stats = await Store.GetStatisticsAsync(new RunStatisticsQuery());

        stats.ByAgent.Count.ShouldBe(2);
        stats.ByAgent[0].AgentName.ShouldBe("high-usage");
        stats.ByAgent[0].TotalRuns.ShouldBe(2);
        stats.ByAgent[0].FailedRuns.ShouldBe(1);
        stats.ByAgent[0].TotalTokens.ShouldBe(150);
        stats.ByAgent[1].AgentName.ShouldBe("low-usage");
    }

    [Fact]
    public async Task Summary_filters_by_agent_name()
    {
        await CompleteRunAsync("alpha", RunStatus.Completed, usage: null);
        await CompleteRunAsync("beta", RunStatus.Completed, usage: null);

        var stats = await Store.GetStatisticsAsync(new RunStatisticsQuery { AgentName = "alpha" });

        stats.TotalRuns.ShouldBe(1);
        stats.ByAgent.ShouldHaveSingleItem().AgentName.ShouldBe("alpha");
    }

    [Fact]
    public async Task Summary_filters_by_start_time()
    {
        var now = DateTimeOffset.UtcNow;

        await Store.StartRunAsync(TestData.Run(TraconId.NewId(), "alpha") with { StartedAt = now.AddHours(-2) });
        await Store.StartRunAsync(TestData.Run(TraconId.NewId(), "alpha") with { StartedAt = now });

        var stats = await Store.GetStatisticsAsync(
            new RunStatisticsQuery { StartedAfter = now.AddHours(-1) });

        stats.TotalRuns.ShouldBe(1);
    }

    [Fact]
    public async Task Summary_limits_agent_breakdown()
    {
        await CompleteRunAsync("alpha", RunStatus.Completed, usage: null);
        await CompleteRunAsync("beta", RunStatus.Completed, usage: null);
        await CompleteRunAsync("gamma", RunStatus.Completed, usage: null);

        var stats = await Store.GetStatisticsAsync(new RunStatisticsQuery { MaxAgents = 2 });

        stats.TotalRuns.ShouldBe(3);
        stats.ByAgent.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Empty_store_summary_returns_zero()
    {
        var stats = await Store.GetStatisticsAsync(new RunStatisticsQuery());

        stats.TotalRuns.ShouldBe(0);
        stats.TotalTokens.ShouldBe(0);
        stats.ByAgent.ShouldBeEmpty();
        stats.ErrorRate.ShouldBeNull();
    }

    // --- Version and experiment breakdown ---

    [Fact]
    public async Task Summary_computes_version_breakdown()
    {
        var v1 = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(v1, "alpha") with { AgentVersion = 1 });
        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = v1,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage { TotalTokens = 10 },
        });

        var v2A = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(v2A, "alpha") with { AgentVersion = 2 });
        await Store.CompleteRunAsync(new RunCompletion { RunId = v2A, Status = RunStatus.Failed, CompletedAt = DateTimeOffset.UtcNow });

        var v2B = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(v2B, "alpha") with { AgentVersion = 2 });
        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = v2B,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage { TotalTokens = 20 },
        });

        // A run with an unknown version must not enter the breakdown.
        await Store.StartRunAsync(TestData.Run(TraconId.NewId(), "alpha"));

        var stats = await Store.GetStatisticsAsync(new RunStatisticsQuery());

        stats.ByVersion.Count.ShouldBe(2);

        var version1 = stats.ByVersion.Single(static v => v.Version == 1);
        version1.AgentName.ShouldBe("alpha");
        version1.TotalRuns.ShouldBe(1);
        version1.FailedRuns.ShouldBe(0);
        version1.TotalTokens.ShouldBe(10);

        var version2 = stats.ByVersion.Single(static v => v.Version == 2);
        version2.TotalRuns.ShouldBe(2);
        version2.FailedRuns.ShouldBe(1);
        version2.TotalTokens.ShouldBe(20);
    }

    [Fact]
    public async Task Experiment_results_are_summarized_per_arm()
    {
        var experimentId = Guid.NewGuid();

        var controlRun = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(controlRun, "alpha") with
        {
            AgentVersion = 1,
            ExperimentId = experimentId,
            Variant = "control",
        });
        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = controlRun,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage { InputTokens = 5, OutputTokens = 5, TotalTokens = 10 },
        });

        var v2Run = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(v2Run, "alpha") with
        {
            AgentVersion = 2,
            ExperimentId = experimentId,
            Variant = "v2",
        });
        await Store.CompleteRunAsync(new RunCompletion { RunId = v2Run, Status = RunStatus.Failed, CompletedAt = DateTimeOffset.UtcNow });

        // A run from another experiment must not enter this experiment's results.
        await Store.StartRunAsync(TestData.Run(TraconId.NewId(), "alpha") with
        {
            ExperimentId = Guid.NewGuid(),
            Variant = "control",
        });

        var results = await Store.GetExperimentResultsAsync(new ExperimentResultsQuery { ExperimentId = experimentId });

        results.Count.ShouldBe(2);

        var control = results.Single(static r => string.Equals(r.Variant, "control", StringComparison.Ordinal));
        control.Version.ShouldBe(1);
        control.TotalRuns.ShouldBe(1);
        control.CompletedRuns.ShouldBe(1);
        control.TotalTokens.ShouldBe(10);
        control.AverageDurationMs.ShouldNotBeNull();

        var v2 = results.Single(static r => string.Equals(r.Variant, "v2", StringComparison.Ordinal));
        v2.Version.ShouldBe(2);
        v2.FailedRuns.ShouldBe(1);
    }

    [Fact]
    public async Task Experiment_results_average_a_run_level_score_written_with_an_empty_message_id()
    {
        // RunScore.MessageId is documented as "if empty, the score belongs to
        // the whole run" -- empty, not null. The score summary
        // reads it that way; the experiment average did not, so the same row
        // counted as run-level in one query and message-level in the other,
        // silently dropping out of the arm's average.
        var scores = await CreateScoreStoreAsync();
        Assert.SkipWhen(scores is null, "This fixture has no score store for the same backend.");

        var experimentId = Guid.NewGuid();
        var runId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(runId, "alpha") with
        {
            ExperimentId = experimentId,
            Variant = "control",
        });
        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
        });

        await scores!.UpsertAsync(new RunScore
        {
            TenantId = AmbientTenant.TenantId,
            RunId = runId,
            MessageId = string.Empty,
            Name = "quality",
            Kind = RunScoreKind.Numeric,
            Value = 80,
            Source = "human",
            CreatedAt = DateTimeOffset.UtcNow,
        });

        var results = await Store.GetExperimentResultsAsync(new ExperimentResultsQuery
        {
            ExperimentId = experimentId,
            TenantId = AmbientTenant.TenantId,
        });

        results.ShouldHaveSingleItem().AverageScore.ShouldBe(80);
    }

    [Fact]
    public async Task Experiment_results_leave_a_message_level_score_out_of_the_average()
    {
        // The other half of the same boundary: widening "run-level" must not
        // swallow real message scores. Without this, a fix that treats every
        // score as run-level would also pass the test above.
        var scores = await CreateScoreStoreAsync();
        Assert.SkipWhen(scores is null, "This fixture has no score store for the same backend.");

        var experimentId = Guid.NewGuid();
        var runId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(runId, "alpha") with
        {
            ExperimentId = experimentId,
            Variant = "control",
        });
        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
        });

        await scores!.UpsertAsync(new RunScore
        {
            TenantId = AmbientTenant.TenantId,
            RunId = runId,
            MessageId = "msg-1",
            Name = "quality",
            Kind = RunScoreKind.Numeric,
            Value = 10,
            Source = "human",
            CreatedAt = DateTimeOffset.UtcNow,
        });

        var results = await Store.GetExperimentResultsAsync(new ExperimentResultsQuery
        {
            ExperimentId = experimentId,
            TenantId = AmbientTenant.TenantId,
        });

        results.ShouldHaveSingleItem().AverageScore.ShouldBeNull();
    }

    [Fact]
    public async Task Experiment_results_return_empty_for_an_experiment_with_no_traffic()
    {
        var results = await Store.GetExperimentResultsAsync(new ExperimentResultsQuery { ExperimentId = Guid.NewGuid() });

        results.ShouldBeEmpty();
    }

    [Fact]
    public async Task Tree_fields_round_trip()
    {
        var rootId = TraconId.NewId();
        var childId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(rootId));
        await Store.StartRunAsync(TestData.Run(childId, "researcher") with
        {
            ParentRunId = rootId,
            RootRunId = rootId,
            Depth = 1,
        });

        var child = await Store.GetRunAsync(childId);

        child.ShouldNotBeNull();
        child.ParentRunId.ShouldBe(rootId);
        child.RootRunId.ShouldBe(rootId);
        child.Depth.ShouldBe(1);

        var root = await Store.GetRunAsync(rootId);

        root.ShouldNotBeNull();
        root.ParentRunId.ShouldBeNull();

        // The root record's root_run_id field stays EMPTY. Writing a value that
        // points the root at itself would turn the "is it a root or a child"
        // question into a second condition in every query.
        root.RootRunId.ShouldBeNull();
        root.Depth.ShouldBe(0);
        root.ChildRunCount.ShouldBe(1);
    }

    [Fact]
    public async Task Workflow_run_lives_in_the_same_table()
    {
        // There is NO SEPARATE TABLE for workflow runs. The
        // distinction is made with the `kind` column, and the agents inside a
        // workflow are attached under the same row using the tree
        // mechanism.
        var workflowRunId = TraconId.NewId();
        var agentRunId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(workflowRunId, "review") with
        {
            Kind = RunKind.Workflow,
            WorkflowName = "review",
        });

        await Store.StartRunAsync(TestData.Run(agentRunId, "writer") with
        {
            ParentRunId = workflowRunId,
            RootRunId = workflowRunId,
            Depth = 1,
        });

        var workflowRun = await Store.GetRunAsync(workflowRunId);

        workflowRun.ShouldNotBeNull();
        workflowRun.Kind.ShouldBe(RunKind.Workflow);
        workflowRun.WorkflowName.ShouldBe("review");
        workflowRun.ChildRunCount.ShouldBe(1);

        // Agent rows keep the default kind; legacy records are read the same way.
        var agentRun = await Store.GetRunAsync(agentRunId);

        agentRun.ShouldNotBeNull();
        agentRun.Kind.ShouldBe(RunKind.Agent);
        agentRun.WorkflowName.ShouldBeNull();
    }

    /// <summary>A step run keeps its kind, its place in the tree and its reported cost.</summary>
    /// <returns>The completion of the case.</returns>
    [Fact]
    public async Task A_step_run_keeps_its_kind_and_its_non_token_cost_in_the_tree()
    {
        // A step of the host's own code is a run with no agent: a store that read an unknown kind back as an agent turn would
        // send it into continuation, and one that left its cost out of the root's tree would lose what it spent.
        var rootId = TraconId.NewId();
        var stepId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(rootId, "pipeline") with { Kind = RunKind.Step });
        await Store.StartRunAsync(TestData.Run(stepId, "render") with
        {
            Kind = RunKind.Step,
            ParentRunId = rootId,
            RootRunId = rootId,
            Depth = 1,
        });

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = stepId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            EventCount = 0,
            NonTokenCost = new RunNonTokenCost { Amount = 0.25m, Currency = "USD", CurrencyCount = 1 },
        });

        var step = (await Store.GetRunAsync(stepId)).ShouldNotBeNull();

        step.Kind.ShouldBe(RunKind.Step);
        step.ParentRunId.ShouldBe(rootId);
        step.NonTokenCost.ShouldNotBeNull().Amount.ShouldBe(0.25m);

        var root = (await Store.GetRunAsync(rootId)).ShouldNotBeNull();

        root.Kind.ShouldBe(RunKind.Step);
        root.TreeNonTokenCost.ShouldNotBeNull().Amount.ShouldBe(0.25m);
    }

    [Fact]
    public async Task List_returns_only_root_runs_by_default()
    {
        var rootId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(rootId));
        await Store.StartRunAsync(TestData.Run(TraconId.NewId(), "researcher") with
        {
            ParentRunId = rootId,
            RootRunId = rootId,
            Depth = 1,
        });

        var roots = await Store.QueryRunsAsync(new RunQuery());

        roots.ShouldHaveSingleItem().Id.ShouldBe(rootId);

        var all = await Store.QueryRunsAsync(new RunQuery { OnlyRootRuns = false });

        all.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Query_session_filter_with_includeChildren_also_returns_child_runs()
    {
        // SessionId is set only on the ROOT run; a child
        // run's own SessionId is NULL. Direct equality, when combined with
        // "includeChildren=true", used to match no child runs at all.
        var rootId = TraconId.NewId();
        var childId = TraconId.NewId();
        var yabanciRootId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(rootId) with { SessionId = "session-1" });
        await Store.StartRunAsync(TestData.Run(childId, "researcher") with
        {
            ParentRunId = rootId,
            RootRunId = rootId,
            Depth = 1,
        });
        await Store.StartRunAsync(TestData.Run(yabanciRootId) with { SessionId = "session-2" });

        var rootOnly = await Store.QueryRunsAsync(new RunQuery { SessionId = "session-1" });

        rootOnly.ShouldHaveSingleItem().Id.ShouldBe(rootId);

        var withChildren = await Store.QueryRunsAsync(new RunQuery { SessionId = "session-1", OnlyRootRuns = false });

        withChildren.Select(static run => run.Id).ShouldBe([rootId, childId], ignoreOrder: true);
    }

    /// <summary>
    /// The session id on a run is the caller's: runs of ids that differ only in letter case belong to two
    /// sessions. A store that folds case answers a query for one with the runs of both.
    /// </summary>
    [Fact]
    public async Task Runs_of_session_ids_that_differ_only_in_case_are_listed_apart()
    {
        var upperRun = TraconId.NewId();
        var lowerRun = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(upperRun) with { SessionId = "Session-A" });
        await Store.StartRunAsync(TestData.Run(lowerRun) with { SessionId = "session-a" });

        (await Store.QueryRunsAsync(new RunQuery { SessionId = "Session-A" })).ShouldHaveSingleItem().Id.ShouldBe(upperRun);
        (await Store.QueryRunsAsync(new RunQuery { SessionId = "session-a" })).ShouldHaveSingleItem().Id.ShouldBe(lowerRun);
        (await Store.QueryRunsAsync(new RunQuery { SessionId = "SESSION-A" })).ShouldBeEmpty();
    }

    /// <summary>
    /// The agent name on a run is the caller's: runs of names that differ only in letter case belong to two
    /// agents. A store that folds case answers a query for one with the runs of both and counts them as one
    /// agent in the statistics.
    /// </summary>
    [Fact]
    public async Task Runs_of_agent_names_that_differ_only_in_case_are_listed_and_counted_apart()
    {
        var upperRun = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(upperRun, "Support"));
        await Store.StartRunAsync(TestData.Run(TraconId.NewId(), "support"));
        await Store.StartRunAsync(TestData.Run(TraconId.NewId(), "support"));

        (await Store.QueryRunsAsync(new RunQuery { AgentName = "Support" })).ShouldHaveSingleItem().Id.ShouldBe(upperRun);
        (await Store.QueryRunsAsync(new RunQuery { AgentName = "support" })).Count.ShouldBe(2);
        (await Store.QueryRunsAsync(new RunQuery { AgentName = "SUPPORT" })).ShouldBeEmpty();

        var statistics = await Store.GetStatisticsAsync(new RunStatisticsQuery());

        var runsByAgent = statistics.ByAgent.ToDictionary(static agent => agent.AgentName, static agent => agent.TotalRuns, StringComparer.Ordinal);

        runsByAgent.Count.ShouldBe(2);
        runsByAgent["Support"].ShouldBe(1);
        runsByAgent["support"].ShouldBe(2);
    }

    [Fact]
    public async Task Parent_filter_overrides_root_filter()
    {
        var rootId = TraconId.NewId();
        var childId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(rootId));
        await Store.StartRunAsync(TestData.Run(childId, "researcher") with
        {
            ParentRunId = rootId,
            RootRunId = rootId,
            Depth = 1,
        });

        // OnlyRootRuns defaults to true; it is deliberately ignored when a
        // parent filter is given. Silently returning an empty list would be a
        // hard-to-debug behavior.
        var children = await Store.QueryRunsAsync(new RunQuery { ParentRunId = rootId });

        children.ShouldHaveSingleItem().Id.ShouldBe(childId);
    }

    [Fact]
    public async Task Tree_query_returns_the_root_and_all_its_descendants()
    {
        var rootId = TraconId.NewId();
        var childId = TraconId.NewId();
        var grandChildId = TraconId.NewId();
        var yabanciId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(rootId));
        await Store.StartRunAsync(TestData.Run(childId, "researcher") with
        {
            ParentRunId = rootId,
            RootRunId = rootId,
            Depth = 1,
        });
        await Store.StartRunAsync(TestData.Run(grandChildId, "summarizer") with
        {
            ParentRunId = childId,
            RootRunId = rootId,
            Depth = 2,
        });
        await Store.StartRunAsync(TestData.Run(yabanciId, "other"));

        var tree = await Store.QueryRunsAsync(new RunQuery { RootRunId = rootId, OnlyRootRuns = false });

        tree.Select(static run => run.Id).ShouldBe([rootId, childId, grandChildId], ignoreOrder: true);
    }

    [Fact]
    public async Task Tree_total_combines_tokens_of_root_and_descendants()
    {
        var rootId = TraconId.NewId();
        var childId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(rootId));
        await Store.StartRunAsync(TestData.Run(childId, "researcher") with
        {
            ParentRunId = rootId,
            RootRunId = rootId,
            Depth = 1,
        });

        await CompleteAsync(rootId, new RunUsage { InputTokens = 10, OutputTokens = 5, TotalTokens = 15 });
        await CompleteAsync(childId, new RunUsage { InputTokens = 30, OutputTokens = 20, TotalTokens = 50 });

        var root = await Store.GetRunAsync(rootId);

        root.ShouldNotBeNull();
        root.Usage!.TotalTokens.ShouldBe(15);

        // The tree total already includes the root's own usage -- do not add
        // Usage and TreeUsage together yourself.
        root.TreeUsage!.TotalTokens.ShouldBe(65);
        root.TreeUsage.InputTokens.ShouldBe(40);
        root.TreeUsage.OutputTokens.ShouldBe(25);

        var child = await Store.GetRunAsync(childId);

        // For a run with no descendants, the tree total equals its own usage.
        child!.TreeUsage!.TotalTokens.ShouldBe(50);
    }

    [Fact]
    public async Task Tree_total_stays_null_when_no_tokens_are_reported()
    {
        var rootId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(rootId));
        await CompleteAsync(rootId, usage: null);

        var root = await Store.GetRunAsync(rootId);

        // Writing zero would make "the provider did not report tokens"
        // indistinguishable from "no tokens were spent at all".
        root!.TreeUsage.ShouldBeNull();
    }

    // --- Cost ---

    [Fact]
    public async Task Cost_is_written_and_read_back()
    {
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId) with { ModelId = "gpt-x" });

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = new RunUsage { InputTokens = 100, OutputTokens = 50, TotalTokens = 150 },
            Cost = new RunCost
            {
                InputCost = 0.1234567891m,
                OutputCost = 0.9876543219m,
                Currency = "USD",
                Source = PricingSource.Catalog,
            },
        });

        var record = await Store.GetRunAsync(runId);

        record.ShouldNotBeNull();
        record.Cost.ShouldNotBeNull();
        record.Cost.Source.ShouldBe(PricingSource.Catalog);
        record.Cost.Currency.ShouldBe("USD");
        // numeric(20,10) must round-trip without rounding.
        record.Cost.InputCost.ShouldBe(0.1234567891m);
        record.Cost.OutputCost.ShouldBe(0.9876543219m);
    }

    [Fact]
    public async Task Cost_fields_are_null_but_source_is_written_as_unknown_when_pricing_is_undefined()
    {
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId) with { ModelId = "never-priced-model" });

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Cost = new RunCost { Source = PricingSource.Unknown },
        });

        var record = await Store.GetRunAsync(runId);

        record!.Cost.ShouldNotBeNull();
        record.Cost.Source.ShouldBe(PricingSource.Unknown);
        // NOT zero: unknown pricing must not be confused with zero cost.
        record.Cost.InputCost.ShouldBeNull();
        record.Cost.OutputCost.ShouldBeNull();
    }

    [Fact]
    public async Task Cost_does_not_exist_at_all_when_model_is_unknown()
    {
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        // Cost is never passed: scenario of a code agent with no model attached.
        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
        });

        var record = await Store.GetRunAsync(runId);

        // When the model is entirely unknown, Cost is NULL; this differs from
        // "model is known but pricing is undefined" (Source=Unknown, still a
        // populated RunCost).
        record!.Cost.ShouldBeNull();
    }

    [Fact]
    public async Task Tree_cost_is_not_summed_with_its_own_cost_separate_fields()
    {
        var rootId = TraconId.NewId();
        var childId = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(rootId) with { ModelId = "gpt-x" });
        await Store.StartRunAsync(TestData.Run(childId, "researcher") with
        {
            ModelId = "gpt-x",
            ParentRunId = rootId,
            RootRunId = rootId,
            Depth = 1,
        });

        await CompleteWithCostAsync(rootId, 1m, 1m);
        await CompleteWithCostAsync(childId, 2m, 3m);

        var root = await Store.GetRunAsync(rootId);

        root.ShouldNotBeNull();
        root.Cost!.InputCost.ShouldBe(1m);
        root.Cost.OutputCost.ShouldBe(1m);

        // The tree total also includes the root's OWN cost; the two are not
        // summed and shown separately (same pattern as RunTreeUsage).
        root.TreeCost!.InputCost.ShouldBe(3m);
        root.TreeCost.OutputCost.ShouldBe(4m);

        var child = await Store.GetRunAsync(childId);

        // For a run with no descendants, the tree total equals its own cost.
        child!.TreeCost!.InputCost.ShouldBe(2m);
        child.TreeCost.OutputCost.ShouldBe(3m);
    }

    [Fact]
    public async Task Summary_aggregates_cost_and_reports_the_undefined_count()
    {
        await CompleteRunWithCostAsync("alpha", "gpt-x", 1m, 1m, PricingSource.Catalog);
        await CompleteRunWithCostAsync("alpha", "gpt-x", 2m, 2m, PricingSource.Catalog);
        await CompleteRunWithCostAsync("beta", "unpriced-model", null, null, PricingSource.Unknown);

        var stats = await Store.GetStatisticsAsync(new RunStatisticsQuery());

        stats.TotalCost.ShouldBe(6m);
        stats.Currency.ShouldBe("USD");
        stats.RunsWithUnknownPricing.ShouldBe(1);

        var model = stats.ByModel.Single(static m => string.Equals(m.ModelId, "gpt-x", StringComparison.Ordinal));
        model.TotalCost.ShouldBe(6m);
    }

    [Fact]
    public async Task Experiment_results_include_cost()
    {
        var experimentId = Guid.NewGuid();

        var controlRun = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(controlRun, "alpha") with
        {
            ModelId = "gpt-x",
            ExperimentId = experimentId,
            Variant = "control",
        });
        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = controlRun,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Cost = new RunCost { InputCost = 1m, OutputCost = 2m, Currency = "USD", Source = PricingSource.Catalog },
        });

        var results = await Store.GetExperimentResultsAsync(new ExperimentResultsQuery { ExperimentId = experimentId });

        var control = results.ShouldHaveSingleItem();
        control.TotalCost.ShouldBe(3m);
        control.Currency.ShouldBe("USD");
    }

    [Fact]
    public async Task Time_series_fills_empty_buckets()
    {
        var now = DateTimeOffset.UtcNow;
        var from = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, TimeSpan.Zero).AddHours(-3);
        var to = from.AddHours(3);

        // Deliberately, no run is placed into the middle bucket (from+1h).
        await Store.StartRunAsync(TestData.Run(TraconId.NewId()) with { StartedAt = from.AddMinutes(5) });
        await Store.StartRunAsync(TestData.Run(TraconId.NewId()) with { StartedAt = from.AddHours(2).AddMinutes(5) });

        var points = await Store.GetTimeSeriesAsync(new RunTimeSeriesQuery { From = from, To = to, Bucket = TimeSeriesBucket.Hour });

        points.Count.ShouldBe(3);
        points[0].Runs.ShouldBe(1);
        points[1].Runs.ShouldBe(0);
        points[2].Runs.ShouldBe(1);
    }

    [Fact]
    public async Task Time_series_does_not_exclude_eval_runs()
    {
        // Unlike /api/stats, the time series does NOT exclude
        // Eval/Workflow runs by default.
        var now = DateTimeOffset.UtcNow;
        var from = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, TimeSpan.Zero).AddHours(-1);
        var to = from.AddHours(1);

        await Store.StartRunAsync(TestData.Run(TraconId.NewId()) with { StartedAt = from.AddMinutes(5), Kind = RunKind.Eval });

        var points = await Store.GetTimeSeriesAsync(new RunTimeSeriesQuery { From = from, To = to, Bucket = TimeSeriesBucket.Hour });

        points.ShouldHaveSingleItem().Runs.ShouldBe(1);
    }

    [Fact]
    public async Task Time_series_throws_when_the_bucket_limit_is_exceeded()
    {
        var from = DateTimeOffset.UtcNow.AddDays(-30);
        var to = DateTimeOffset.UtcNow;

        var exception = await Should.ThrowAsync<TraconException>(async () =>
            await Store.GetTimeSeriesAsync(new RunTimeSeriesQuery { From = from, To = to, Bucket = TimeSeriesBucket.Hour }));

        exception.Message.ShouldContain("500");
    }

    /// <summary>
    /// An instant is an instant: the year it falls in does not decide whether a series can be read.
    /// </summary>
    /// <remarks>
    /// The ranges sit on the edges of the stores' own date types. SQL Server's <c>datetime</c> starts in 1753 and its
    /// <c>datetime2</c> stops at the end of 9999, so a bucket that was added to after the last one overflowed;
    /// PostgreSQL reads the first and the last instant of <see cref="DateTimeOffset"/> as its infinities, and a
    /// series generated up to infinity never ends. The in-memory store walked past the last bucket of 9999.
    /// </remarks>
    [Theory]
    [InlineData("0441-05-04T00:00:00Z", "0441-05-05T00:00:00Z", TimeSeriesBucket.Hour, 24, "0441-05-04T00:00:00Z", "0441-05-04T23:00:00Z")]
    [InlineData("0001-01-01T00:00:00Z", "0001-01-02T00:00:00Z", TimeSeriesBucket.Hour, 24, "0001-01-01T00:00:00Z", "0001-01-01T23:00:00Z")]
    [InlineData("0001-01-01T00:00:00Z", "0001-01-03T00:00:00Z", TimeSeriesBucket.Day, 2, "0001-01-01T00:00:00Z", "0001-01-02T00:00:00Z")]
    [InlineData("1752-12-31T20:00:00Z", "1753-01-01T04:00:00Z", TimeSeriesBucket.Hour, 8, "1752-12-31T20:00:00Z", "1753-01-01T03:00:00Z")]
    [InlineData("9999-12-30T00:00:00Z", "9999-12-31T23:59:59.9999999Z", TimeSeriesBucket.Hour, 48, "9999-12-30T00:00:00Z", "9999-12-31T23:00:00Z")]
    [InlineData("9999-12-30T00:00:00Z", "9999-12-31T23:59:59.9999999Z", TimeSeriesBucket.Day, 2, "9999-12-30T00:00:00Z", "9999-12-31T00:00:00Z")]
    [InlineData("9999-12-31T22:30:00Z", "9999-12-31T23:30:00Z", TimeSeriesBucket.Hour, 2, "9999-12-31T22:00:00Z", "9999-12-31T23:00:00Z")]
    public async Task Time_series_answers_a_range_anywhere_in_the_years_a_date_can_hold(
        string from,
        string to,
        TimeSeriesBucket bucket,
        int expectedCount,
        string expectedFirst,
        string expectedLast)
    {
        var points = await Store.GetTimeSeriesAsync(new RunTimeSeriesQuery
        {
            From = Instant(from),
            To = Instant(to),
            Bucket = bucket,
        });

        points.Count.ShouldBe(expectedCount);
        points[0].Bucket.ShouldBe(Instant(expectedFirst));
        points[^1].Bucket.ShouldBe(Instant(expectedLast));
        points.ShouldAllBe(static point => point.Runs == 0);

        var step = RunTimeSeriesBucketing.StepFor(bucket);

        for (var index = 1; index < points.Count; index++)
        {
            (points[index].Bucket - points[index - 1].Bucket).ShouldBe(step);
        }
    }

    /// <summary>A run that started in a year the legacy date types cannot hold is counted in its own bucket.</summary>
    [Theory]
    [InlineData("0441-05-04T10:30:00Z", "0441-05-04T00:00:00Z", "0441-05-05T00:00:00Z", "0441-05-04T10:00:00Z")]
    [InlineData("0001-01-01T00:10:00Z", "0001-01-01T00:00:00Z", "0001-01-02T00:00:00Z", "0001-01-01T00:00:00Z")]
    [InlineData("1752-12-31T23:59:00Z", "1752-12-31T20:00:00Z", "1753-01-01T04:00:00Z", "1752-12-31T23:00:00Z")]
    [InlineData("9999-12-31T23:30:00Z", "9999-12-31T00:00:00Z", "9999-12-31T23:59:59Z", "9999-12-31T23:00:00Z")]
    public async Task Time_series_counts_a_run_that_started_at_either_end_of_the_date_range_in_its_own_bucket(
        string startedAt,
        string from,
        string to,
        string expectedBucket)
    {
        await Store.StartRunAsync(TestData.Run(TraconId.NewId()) with { StartedAt = Instant(startedAt) });

        var points = await Store.GetTimeSeriesAsync(new RunTimeSeriesQuery
        {
            From = Instant(from),
            To = Instant(to),
            Bucket = TimeSeriesBucket.Hour,
        });

        var counted = points.Where(static point => point.Runs > 0).ShouldHaveSingleItem();
        counted.Bucket.ShouldBe(Instant(expectedBucket));
        counted.Runs.ShouldBe(1);
    }

    private static DateTimeOffset Instant(string value)
        => DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task Cost_recalculation_updates_the_target_row()
    {
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId) with { ModelId = "gpt-x" });
        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Cost = new RunCost { Source = PricingSource.Unknown },
        });

        await Store.UpdateRunCostAsync(runId, new RunCost
        {
            InputCost = 5m,
            OutputCost = 5m,
            Currency = "USD",
            Source = PricingSource.Configuration,
        }, AmbientTenant.TenantId);

        var record = await Store.GetRunAsync(runId);

        record!.Cost!.Source.ShouldBe(PricingSource.Configuration);
        record.Cost.InputCost.ShouldBe(5m);
    }

    private async Task CompleteWithCostAsync(Guid runId, decimal inputCost, decimal outputCost)
        => await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Cost = new RunCost
            {
                InputCost = inputCost,
                OutputCost = outputCost,
                Currency = "USD",
                Source = PricingSource.Catalog,
            },
        });

    private async Task CompleteRunWithCostAsync(
        string agentName,
        string modelId,
        decimal? inputCost,
        decimal? outputCost,
        PricingSource source)
    {
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId, agentName) with { ModelId = modelId });

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Cost = new RunCost { InputCost = inputCost, OutputCost = outputCost, Currency = "USD", Source = source },
        });
    }

    private async Task CompleteAsync(Guid runId, RunUsage? usage)
        => await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = usage,
        });

    private async Task CompleteRunAsync(string agentName, RunStatus status, RunUsage? usage)
    {
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId, agentName));

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = status,
            CompletedAt = DateTimeOffset.UtcNow,
            Usage = usage,
        });
    }

    private async Task FailedRunAsync(RunErrorClass errorClass, string fingerprint, string message)
    {
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Failed,
            CompletedAt = DateTimeOffset.UtcNow,
            Error = new RunError
            {
                Type = "test_error",
                Message = message,
                Class = errorClass,
                Fingerprint = fingerprint,
            },
        });
    }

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

    // A run that is running is marked when it starts, and the mark is the store's own clock (a database server's, for a
    // store that shares its database), so it cannot be backdated: a test that needs an orphan lets a short threshold pass.
    // The start time some of these runs are given (ten minutes back) is what a store that keeps no mark of its own ages a
    // run by; a store that marks a run when it starts ages the mark, and the start time does not matter to it.
    private static readonly TimeSpan OrphanThreshold = TimeSpan.FromMilliseconds(200);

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

    /// <summary>The longest, in time, a claim with a threshold shorter than the store's clock step is asked again.</summary>
    private static readonly TimeSpan ClockStepBudget = TimeSpan.FromSeconds(10);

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

    // --- Cross-instance run cancellation ---

    private static readonly TimeSpan CancelTimeTolerance = TimeSpan.FromSeconds(1);

    [Fact]
    public async Task RequestCancellationAsync_records_the_request_and_the_next_heartbeat_returns_it_with_the_tenant()
    {
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));
        var requestedAt = DateTimeOffset.UtcNow;

        (await Store.RequestCancellationAsync(runId, TenantA, requestedAt)).ShouldBeTrue();

        var record = (await Store.GetRunAsync(runId))!;
        record.Status.ShouldBe(RunStatus.Running);
        record.CancelRequestedAt!.Value.ShouldBe(requestedAt, CancelTimeTolerance);

        var requests = await Store.TouchHeartbeatAsync([runId]);

        var request = requests.ShouldHaveSingleItem();
        request.RunId.ShouldBe(runId);
        request.TenantId.ShouldBe(TenantA);
        request.RequestedAt.ShouldBe(requestedAt, CancelTimeTolerance);
    }

    [Fact]
    public async Task RequestCancellationAsync_works_on_a_Queued_run()
    {
        // A workflow run that waits in its process for a concurrency slot is Queued, and so is a
        // run whose job nobody leased yet: the request reaches both.
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId) with { Status = RunStatus.Queued });

        (await Store.RequestCancellationAsync(runId, TenantA, DateTimeOffset.UtcNow)).ShouldBeTrue();

        (await Store.GetRunAsync(runId))!.CancelRequestedAt.ShouldNotBeNull();
        (await Store.TouchHeartbeatAsync([runId])).ShouldHaveSingleItem().RunId.ShouldBe(runId);
    }

    [Theory]
    [InlineData(RunStatus.AwaitingInput)]
    [InlineData(RunStatus.AwaitingApproval)]
    public async Task RequestCancellationAsync_works_on_a_run_that_waits_for_a_person(RunStatus waiting)
    {
        // A run that waits for an answer or an approval is closed by the cancellation itself, and the row
        // says that somebody asked: the request is stamped before the close, and the close keeps it.
        // No process beats for a waiting run, so the heartbeat does not hand it back.
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));
        await Store.CompleteRunAsync(new RunCompletion { RunId = runId, Status = waiting, CompletedAt = DateTimeOffset.UtcNow });
        var requestedAt = DateTimeOffset.UtcNow;

        (await Store.RequestCancellationAsync(runId, TenantA, requestedAt)).ShouldBeTrue();

        var record = (await Store.GetRunAsync(runId))!;
        record.Status.ShouldBe(waiting);
        record.CancelRequestedAt!.Value.ShouldBe(requestedAt, CancelTimeTolerance);
        (await Store.TouchHeartbeatAsync([runId])).ShouldBeEmpty();

        await Store.CompleteRunAsync(new RunCompletion { RunId = runId, Status = RunStatus.Canceled, CompletedAt = DateTimeOffset.UtcNow });

        var closed = (await Store.GetRunAsync(runId))!;
        closed.Status.ShouldBe(RunStatus.Canceled);
        closed.CancelRequestedAt!.Value.ShouldBe(requestedAt, CancelTimeTolerance);
    }

    [Fact]
    public async Task RequestCancellationAsync_ignores_another_tenants_waiting_run()
    {
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));
        await Store.CompleteRunAsync(new RunCompletion { RunId = runId, Status = RunStatus.AwaitingInput, CompletedAt = DateTimeOffset.UtcNow });

        (await Store.RequestCancellationAsync(runId, TenantB, DateTimeOffset.UtcNow)).ShouldBeFalse();

        (await Store.GetRunAsync(runId))!.CancelRequestedAt.ShouldBeNull();
    }

    [Fact]
    public async Task RequestCancellationAsync_keeps_the_first_time_and_stays_true()
    {
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));
        var first = DateTimeOffset.UtcNow.AddSeconds(-30);

        (await Store.RequestCancellationAsync(runId, TenantA, first)).ShouldBeTrue();
        (await Store.RequestCancellationAsync(runId, TenantA, first.AddSeconds(20))).ShouldBeTrue();

        (await Store.GetRunAsync(runId))!.CancelRequestedAt!.Value.ShouldBe(first, CancelTimeTolerance);
    }

    [Fact]
    public async Task RequestCancellationAsync_is_false_for_a_terminal_run_and_leaves_the_row_alone()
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

        (await Store.RequestCancellationAsync(runId, TenantA, DateTimeOffset.UtcNow)).ShouldBeFalse();

        var record = (await Store.GetRunAsync(runId))!;
        record.Status.ShouldBe(RunStatus.Completed);
        record.CancelRequestedAt.ShouldBeNull();
    }

    [Fact]
    public async Task RequestCancellationAsync_is_false_for_an_unknown_run()
    {
        AmbientTenant.TenantId = TenantA;

        (await Store.RequestCancellationAsync(TraconId.NewId(), TenantA, DateTimeOffset.UtcNow)).ShouldBeFalse();
    }

    [Fact]
    public async Task RequestCancellationAsync_ignores_another_tenants_run()
    {
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        (await Store.RequestCancellationAsync(runId, TenantB, DateTimeOffset.UtcNow)).ShouldBeFalse();

        (await Store.GetRunAsync(runId))!.CancelRequestedAt.ShouldBeNull();
        (await Store.TouchHeartbeatAsync([runId])).ShouldBeEmpty();
    }

    [Fact]
    public async Task RequestCancellationAsync_uses_the_expected_tenant_and_not_the_ambient_one()
    {
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        // The caller states the run's tenant; whatever is ambient on its thread does not count.
        AmbientTenant.TenantId = TenantB;
        (await Store.RequestCancellationAsync(runId, TenantA, DateTimeOffset.UtcNow)).ShouldBeTrue();

        AmbientTenant.TenantId = TenantA;
        (await Store.TouchHeartbeatAsync([runId])).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task TouchHeartbeatAsync_returns_only_requested_active_rows_with_their_tenant()
    {
        var requestedA = TraconId.NewId();
        var requestedB = TraconId.NewId();
        var untouched = TraconId.NewId();
        var requestedThenCompleted = TraconId.NewId();
        var requestedButNotAsked = TraconId.NewId();

        AmbientTenant.TenantId = TenantA;
        await Store.StartRunAsync(TestData.Run(requestedA));
        await Store.StartRunAsync(TestData.Run(untouched));
        await Store.StartRunAsync(TestData.Run(requestedThenCompleted));
        await Store.StartRunAsync(TestData.Run(requestedButNotAsked));
        AmbientTenant.TenantId = TenantB;
        await Store.StartRunAsync(TestData.Run(requestedB));

        await Store.RequestCancellationAsync(requestedA, TenantA, DateTimeOffset.UtcNow);
        await Store.RequestCancellationAsync(requestedB, TenantB, DateTimeOffset.UtcNow);
        await Store.RequestCancellationAsync(requestedThenCompleted, TenantA, DateTimeOffset.UtcNow);
        await Store.RequestCancellationAsync(requestedButNotAsked, TenantA, DateTimeOffset.UtcNow);
        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = requestedThenCompleted,
            Status = RunStatus.Canceled,
            CompletedAt = DateTimeOffset.UtcNow,
        });

        // The heartbeat is tenant-agnostic: ids come from the calling process's own ledger and the
        // answer carries each run's OWN tenant. A request on a row the caller did not name stays out.
        var requests = await Store.TouchHeartbeatAsync(
            [requestedA, requestedB, untouched, requestedThenCompleted, TraconId.NewId()]);

        requests.Count.ShouldBe(2);
        requests.Single(request => request.RunId == requestedA).TenantId.ShouldBe(TenantA);
        requests.Single(request => request.RunId == requestedB).TenantId.ShouldBe(TenantB);
    }

    [Fact]
    public async Task TouchHeartbeatAsync_returns_an_empty_list_when_no_request_was_written()
    {
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId));

        (await Store.TouchHeartbeatAsync([runId])).ShouldBeEmpty();
        (await Store.TouchHeartbeatAsync([])).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_request_written_while_Queued_survives_the_upsert_to_Running()
    {
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        var queued = TestData.Run(runId) with { Status = RunStatus.Queued };
        await Store.StartRunAsync(queued);
        await Store.RequestCancellationAsync(runId, TenantA, DateTimeOffset.UtcNow);

        // The worker writes the same row again when it starts the run. The request must not vanish.
        await Store.StartRunAsync(queued with { Status = RunStatus.Running });

        (await Store.GetRunAsync(runId))!.CancelRequestedAt.ShouldNotBeNull();
        (await Store.TouchHeartbeatAsync([runId])).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ClaimOrphanedRunsAsync_returns_the_cancellation_request_of_the_run_it_closes()
    {
        // The owner died before it read the request. Reconciliation closes the row as Failed (the
        // process died) and must see the request, so it does not open a continuation of the work.
        AmbientTenant.TenantId = TenantA;

        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId) with { StartedAt = DateTimeOffset.UtcNow.AddMinutes(-10) });
        await Store.RequestCancellationAsync(runId, TenantA, DateTimeOffset.UtcNow.AddMinutes(-9));

        await LetTheMarkAgeAsync();

        var claimed = await Store.ClaimOrphanedRunsAsync(
            staleAfter: OrphanThreshold,
            max: 10);

        var record = claimed.Single(candidate => candidate.Id == runId);
        record.Status.ShouldBe(RunStatus.Failed);
        record.CancelRequestedAt.ShouldNotBeNull();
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
