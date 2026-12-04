namespace Tracon.Testing.Contracts.Storage;

// The scenarios for appending and reading the event stream of a run.
public abstract partial class RunStoreContract
{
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
}
