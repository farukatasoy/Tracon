namespace Tracon.Testing.Contracts.Storage;

/// <summary>
/// The scenarios for the status and label conditions of <see cref="RunQuery"/> and for
/// <see cref="IRunStore.ListLatestByLabelAsync"/>.
/// </summary>
public abstract partial class RunStoreContract
{
    // A fixed start time keeps the order of the runs a test makes the only thing the store can sort by. Whole minutes
    // survive every store's timestamp precision.
    private static readonly DateTimeOffset LabelQueryBase = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private static Dictionary<string, string> Labels(params (string Key, string Value)[] pairs)
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var (key, value) in pairs)
        {
            labels[key] = value;
        }

        return labels;
    }

    private static Guid FixedRunId(int number)
        => Guid.Parse($"00000000-0000-0000-0000-{number.ToString("D12", System.Globalization.CultureInfo.InvariantCulture)}");

    /// <summary>Starts a run with the given labels and, when the status is a closed one, closes it.</summary>
    private async Task<Guid> StartLabeledRunAsync(
        Dictionary<string, string>? labels,
        RunStatus status = RunStatus.Running,
        int minute = 0,
        string agent = "test-agent",
        Guid? id = null,
        string? userId = null,
        RunKind kind = RunKind.Agent,
        Guid? parentRunId = null)
    {
        var runId = id ?? TraconId.NewId();
        var startedAt = LabelQueryBase.AddMinutes(minute);

        await Store.StartRunAsync(TestData.Run(runId, agent) with
        {
            Labels = labels,
            UserId = userId,
            Kind = kind,
            StartedAt = startedAt,
            Status = status == RunStatus.Queued ? RunStatus.Queued : RunStatus.Running,
            ParentRunId = parentRunId,
            RootRunId = parentRunId,
            Depth = parentRunId is null ? 0 : 1,
        });

        if (status is RunStatus.Completed or RunStatus.Failed or RunStatus.Canceled)
        {
            await Store.CompleteRunAsync(new RunCompletion
            {
                RunId = runId,
                Status = status,
                CompletedAt = startedAt.AddSeconds(5),
                Error = status == RunStatus.Failed ? new RunError { Type = "Failure", Message = "failed" } : null,
            });
        }

        return runId;
    }

    [Fact]
    public async Task Query_filters_by_several_statuses()
    {
        var queued = await StartLabeledRunAsync(labels: null, RunStatus.Queued, minute: 1);
        var running = await StartLabeledRunAsync(labels: null, RunStatus.Running, minute: 2);
        await StartLabeledRunAsync(labels: null, RunStatus.Completed, minute: 3);
        var failed = await StartLabeledRunAsync(labels: null, RunStatus.Failed, minute: 4);
        await StartLabeledRunAsync(labels: null, RunStatus.Canceled, minute: 5);

        var records = await Store.QueryRunsAsync(new RunQuery { Statuses = [RunStatus.Queued, RunStatus.Running, RunStatus.Failed] });

        records.Select(static run => run.Id).ShouldBe([failed, running, queued], "the three statuses, newest first");
    }

    [Fact]
    public async Task Query_with_an_empty_status_list_applies_no_status_filter_and_a_repeated_status_counts_once()
    {
        await StartLabeledRunAsync(labels: null, RunStatus.Completed, minute: 1);
        await StartLabeledRunAsync(labels: null, RunStatus.Failed, minute: 2);

        (await Store.QueryRunsAsync(new RunQuery { Statuses = [] })).Count.ShouldBe(2);
        (await Store.QueryRunsAsync(new RunQuery { Statuses = null })).Count.ShouldBe(2);

        var records = await Store.QueryRunsAsync(new RunQuery { Statuses = [RunStatus.Failed, RunStatus.Failed] });

        records.ShouldHaveSingleItem().Status.ShouldBe(RunStatus.Failed);
    }

    [Fact]
    public async Task Query_filters_by_a_list_of_values_of_one_label_key()
    {
        var payments = await StartLabeledRunAsync(Labels(("team", "payments")), minute: 1);
        var billing = await StartLabeledRunAsync(Labels(("team", "billing")), minute: 2);
        await StartLabeledRunAsync(Labels(("team", "support")), minute: 3);
        await StartLabeledRunAsync(Labels(("env", "prod")), minute: 4);
        await StartLabeledRunAsync(labels: null, minute: 5);

        var records = await Store.QueryRunsAsync(new RunQuery
        {
            Labels = [new RunLabelFilter { Key = "team", Values = ["payments", "billing", "unknown"] }],
        });

        records.Select(static run => run.Id).ShouldBe([billing, payments]);
    }

    [Fact]
    public async Task Query_combines_label_filters_with_and()
    {
        // team IN (payments, billing) AND env = prod AND the key "ticket" present.
        var match = await StartLabeledRunAsync(Labels(("team", "payments"), ("env", "prod"), ("ticket", "T-1")), minute: 1);
        await StartLabeledRunAsync(Labels(("team", "payments"), ("env", "dev"), ("ticket", "T-2")), minute: 2);
        await StartLabeledRunAsync(Labels(("team", "support"), ("env", "prod"), ("ticket", "T-3")), minute: 3);
        await StartLabeledRunAsync(Labels(("team", "billing"), ("env", "prod")), minute: 4);
        var second = await StartLabeledRunAsync(Labels(("team", "billing"), ("env", "prod"), ("ticket", "")), minute: 5);

        var records = await Store.QueryRunsAsync(new RunQuery
        {
            Labels =
            [
                new RunLabelFilter { Key = "team", Values = ["payments", "billing"] },
                new RunLabelFilter { Key = "env", Values = ["prod"] },
                new RunLabelFilter { Key = "ticket" },
            ],
        });

        records.Select(static run => run.Id).ShouldBe([second, match], "a ticket whose value is the empty string still carries the key");
    }

    [Fact]
    public async Task Query_combines_statuses_and_label_values_in_one_call()
    {
        // The queued, running or failed runs of four content items: the question an application asks to rebuild its
        // pipeline state from the run table, in one call.
        var queued = await StartLabeledRunAsync(Labels(("contentId", "c-1")), RunStatus.Queued, minute: 1);
        var running = await StartLabeledRunAsync(Labels(("contentId", "c-2")), RunStatus.Running, minute: 2);
        await StartLabeledRunAsync(Labels(("contentId", "c-3")), RunStatus.Completed, minute: 3);
        var failed = await StartLabeledRunAsync(Labels(("contentId", "c-4")), RunStatus.Failed, minute: 4);
        await StartLabeledRunAsync(Labels(("contentId", "c-5")), RunStatus.Failed, minute: 5);
        await StartLabeledRunAsync(labels: null, RunStatus.Failed, minute: 6);

        var records = await Store.QueryRunsAsync(new RunQuery
        {
            Statuses = [RunStatus.Queued, RunStatus.Running, RunStatus.Failed],
            Labels = [new RunLabelFilter { Key = "contentId", Values = ["c-1", "c-2", "c-3", "c-4"] }],
        });

        records.Select(static run => run.Id).ShouldBe([failed, running, queued]);
    }

    [Fact]
    public async Task Query_label_filters_never_return_the_runs_of_another_tenant()
    {
        AmbientTenant.TenantId = TenantA;
        var mine = await StartLabeledRunAsync(Labels(("team", "payments")), minute: 1);

        AmbientTenant.TenantId = TenantB;
        var theirs = await StartLabeledRunAsync(Labels(("team", "payments")), minute: 2);

        var filter = new RunQuery
        {
            Statuses = [RunStatus.Running],
            Labels = [new RunLabelFilter { Key = "team", Values = ["payments", "billing"] }],
        };

        AmbientTenant.TenantId = TenantA;
        (await Store.QueryRunsAsync(filter)).ShouldHaveSingleItem().Id.ShouldBe(mine);

        AmbientTenant.TenantId = TenantB;
        (await Store.QueryRunsAsync(filter)).ShouldHaveSingleItem().Id.ShouldBe(theirs);

        // A key-only filter is bound to the tenant the same way.
        (await Store.QueryRunsAsync(new RunQuery { Labels = [new RunLabelFilter { Key = "team" }] })).ShouldHaveSingleItem().Id.ShouldBe(theirs);
    }

    [Fact]
    public async Task Query_label_filters_treat_characters_of_a_key_or_value_as_text()
    {
        // 🚨 The key is free text. A store that builds a JSON path or a statement from it would match the wrong run, or
        // none, or run what the key says. Every run here carries one odd key and every filter must find exactly its own.
        var keys = new[]
        {
            "a\"b",
            "a.b",
            "$x",
            "it's",
            "x]",
            "[y",
            "a b",
            "a\\b",
            "100%",
            "snake_case",
            "café-naïve",
            "key'; DROP TABLE runs; --",
            "{\"a\":1}",
            "$.team",
        };

        var ids = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var minute = 0;

        foreach (var key in keys)
        {
            minute++;
            ids[key] = await StartLabeledRunAsync(Labels((key, "v \"quoted\" 'single' \\ % _ {\"k\":1}")), minute: minute);
        }

        // A run with a plain key that the odd keys must not be read as.
        await StartLabeledRunAsync(Labels(("team", "payments"), ("a", "1"), ("b", "2")), minute: ++minute);

        foreach (var key in keys)
        {
            var byKey = await Store.QueryRunsAsync(new RunQuery { Labels = [new RunLabelFilter { Key = key }] });

            byKey.ShouldHaveSingleItem($"the key {key}").Id.ShouldBe(ids[key]);

            var byValue = await Store.QueryRunsAsync(new RunQuery
            {
                Labels = [new RunLabelFilter { Key = key, Values = ["v \"quoted\" 'single' \\ % _ {\"k\":1}", "other"] }],
            });

            byValue.ShouldHaveSingleItem($"the key {key} with its value").Id.ShouldBe(ids[key]);
        }

        // Nothing here is a wildcard, a path or a pattern.
        foreach (var odd in new[] { "te%", "t_am", "$.team", "team' OR '1'='1", "a.b.c", "$['team']", "*" })
        {
            (await Store.QueryRunsAsync(new RunQuery { Labels = [new RunLabelFilter { Key = odd }] }))
                .Where(run => run.Labels!.ContainsKey("team"))
                .ShouldBeEmpty($"the key {odd} names no label of the team run");
        }

        (await Store.QueryRunsAsync(new RunQuery { Labels = [new RunLabelFilter { Key = "team", Values = ["pay%", "p_yments", "payments' OR '1'='1"] }] }))
            .ShouldBeEmpty("a value is compared as a whole text");
    }

    [Fact]
    public async Task Query_label_values_are_compared_exactly()
    {
        // Letter case, surrounding spaces and the empty value are three different values, in every store.
        var lower = await StartLabeledRunAsync(Labels(("team", "payments")), minute: 1);
        var upper = await StartLabeledRunAsync(Labels(("team", "Payments")), minute: 2);
        var spaced = await StartLabeledRunAsync(Labels(("team", "payments ")), minute: 3);
        var empty = await StartLabeledRunAsync(Labels(("team", string.Empty)), minute: 4);

        (await Store.QueryRunsAsync(new RunQuery { Labels = [new RunLabelFilter { Key = "team", Values = ["payments"] }] }))
            .ShouldHaveSingleItem().Id.ShouldBe(lower);

        (await Store.QueryRunsAsync(new RunQuery { Labels = [new RunLabelFilter { Key = "team", Values = ["Payments"] }] }))
            .ShouldHaveSingleItem().Id.ShouldBe(upper);

        (await Store.QueryRunsAsync(new RunQuery { Labels = [new RunLabelFilter { Key = "team", Values = ["payments "] }] }))
            .ShouldHaveSingleItem().Id.ShouldBe(spaced);

        (await Store.QueryRunsAsync(new RunQuery { Labels = [new RunLabelFilter { Key = "team", Values = [string.Empty] }] }))
            .ShouldHaveSingleItem().Id.ShouldBe(empty);

        (await Store.QueryRunsAsync(new RunQuery { Labels = [new RunLabelFilter { Key = "Team" }] }))
            .ShouldBeEmpty("a key is compared exactly too");
    }

    [Fact]
    public async Task Query_label_filters_are_read_with_the_same_paging_as_every_other_filter()
    {
        for (var index = 0; index < 5; index++)
        {
            await StartLabeledRunAsync(Labels(("team", "payments")), minute: index);
        }

        var page = await Store.QueryRunsAsync(new RunQuery
        {
            Labels = [new RunLabelFilter { Key = "team", Values = ["payments", "billing"] }],
            Skip = 1,
            Take = 2,
        });

        page.Select(static run => run.StartedAt).ShouldBe([LabelQueryBase.AddMinutes(3), LabelQueryBase.AddMinutes(2)]);
    }

    [Fact]
    public async Task ListLatestByLabelAsync_returns_the_newest_run_of_each_value()
    {
        // c-1 has three runs, c-2 two, c-3 one. A run without the key, and a run with another key, are not considered.
        await StartLabeledRunAsync(Labels(("contentId", "c-1")), RunStatus.Failed, minute: 1);
        var c1 = await StartLabeledRunAsync(Labels(("contentId", "c-1")), RunStatus.Completed, minute: 6);
        await StartLabeledRunAsync(Labels(("contentId", "c-1")), RunStatus.Failed, minute: 3);
        await StartLabeledRunAsync(Labels(("contentId", "c-2")), RunStatus.Running, minute: 2);
        var c2 = await StartLabeledRunAsync(Labels(("contentId", "c-2")), RunStatus.Running, minute: 5);
        var c3 = await StartLabeledRunAsync(Labels(("contentId", "c-3")), RunStatus.Queued, minute: 4);
        await StartLabeledRunAsync(labels: null, minute: 9);
        await StartLabeledRunAsync(Labels(("other", "c-1")), minute: 10);

        var records = await Store.ListLatestByLabelAsync(new LatestRunQuery { LabelKey = "contentId" });

        records.Select(static run => run.Id).ShouldBe([c1, c2, c3], "one run for each value, the newest start first");
        records.Select(static run => run.Labels!["contentId"]).ShouldBe(["c-1", "c-2", "c-3"]);

        // The record is the same one the list returns: a full run, not a projection.
        var listed = (await Store.QueryRunsAsync(new RunQuery { Labels = [new RunLabelFilter { Key = "contentId", Values = ["c-1"] }] }))
            .Single(static run => run.Status == RunStatus.Completed);

        records[0].AgentName.ShouldBe(listed.AgentName);
        records[0].Status.ShouldBe(listed.Status);
        records[0].StartedAt.ShouldBe(listed.StartedAt, TimeSpan.FromMilliseconds(1));
        records[0].CompletedAt.ShouldNotBeNull();
        records[0].Labels.ShouldBe(listed.Labels);
    }

    [Fact]
    public async Task ListLatestByLabelAsync_applies_the_status_to_the_newest_run_and_not_before_the_grouping()
    {
        // c-1: a failure, then a run that completed. The failure is old news and must not be listed.
        await StartLabeledRunAsync(Labels(("contentId", "c-1")), RunStatus.Failed, minute: 1);
        await StartLabeledRunAsync(Labels(("contentId", "c-1")), RunStatus.Completed, minute: 2);

        // c-2: a run that completed, then a failure. The newest run failed.
        await StartLabeledRunAsync(Labels(("contentId", "c-2")), RunStatus.Completed, minute: 3);
        var c2 = await StartLabeledRunAsync(Labels(("contentId", "c-2")), RunStatus.Failed, minute: 4);

        // c-3: only a failure.
        var c3 = await StartLabeledRunAsync(Labels(("contentId", "c-3")), RunStatus.Failed, minute: 5);

        // c-4: a failure, then a run that is still going.
        await StartLabeledRunAsync(Labels(("contentId", "c-4")), RunStatus.Failed, minute: 6);
        await StartLabeledRunAsync(Labels(("contentId", "c-4")), RunStatus.Running, minute: 7);

        var failed = await Store.ListLatestByLabelAsync(new LatestRunQuery
        {
            LabelKey = "contentId",
            LatestStatuses = [RunStatus.Failed],
        });

        failed.Select(static run => run.Id).ShouldBe([c3, c2]);

        var unfinished = await Store.ListLatestByLabelAsync(new LatestRunQuery
        {
            LabelKey = "contentId",
            LatestStatuses = [RunStatus.Running, RunStatus.Queued],
        });

        unfinished.ShouldHaveSingleItem().Labels!["contentId"].ShouldBe("c-4");

        var several = await Store.ListLatestByLabelAsync(new LatestRunQuery
        {
            LabelKey = "contentId",
            LatestStatuses = [RunStatus.Failed, RunStatus.Completed],
        });

        several.Select(static run => run.Labels!["contentId"]).ShouldBe(["c-3", "c-2", "c-1"]);
    }

    [Fact]
    public async Task ListLatestByLabelAsync_breaks_a_tie_on_the_start_time_with_the_larger_run_id()
    {
        var older = await StartLabeledRunAsync(Labels(("contentId", "c-1")), RunStatus.Failed, minute: 1, id: FixedRunId(1));
        var newer = await StartLabeledRunAsync(Labels(("contentId", "c-1")), RunStatus.Completed, minute: 1, id: FixedRunId(2));

        var latest = await Store.ListLatestByLabelAsync(new LatestRunQuery { LabelKey = "contentId" });

        latest.ShouldHaveSingleItem().Id.ShouldBe(newer);
        latest[0].Id.ShouldNotBe(older);

        // The same rule orders two values that started at the same instant.
        var otherLow = await StartLabeledRunAsync(Labels(("contentId", "c-2")), minute: 1, id: FixedRunId(3));
        var otherHigh = await StartLabeledRunAsync(Labels(("contentId", "c-3")), minute: 1, id: FixedRunId(4));

        (await Store.ListLatestByLabelAsync(new LatestRunQuery { LabelKey = "contentId" }))
            .Select(static run => run.Id)
            .ShouldBe([otherHigh, otherLow, newer]);
    }

    [Fact]
    public async Task ListLatestByLabelAsync_pages_the_values_without_repeating_or_skipping_one()
    {
        // Seven values whose newest runs start at the same instant in pairs, so the order is only stable if the id
        // breaks the tie the same way on every page.
        var expected = new List<Guid>();

        for (var index = 1; index <= 7; index++)
        {
            expected.Add(await StartLabeledRunAsync(Labels(("contentId", $"c-{index}")), minute: index / 2, id: FixedRunId(index)));
        }

        expected.Reverse();

        var paged = new List<Guid>();

        for (var skip = 0; skip < 8; skip += 3)
        {
            var page = await Store.ListLatestByLabelAsync(new LatestRunQuery { LabelKey = "contentId", Skip = skip, Take = 3 });

            paged.AddRange(page.Select(static run => run.Id));
        }

        var all = await Store.ListLatestByLabelAsync(new LatestRunQuery { LabelKey = "contentId" });

        all.Select(static run => run.Id).ShouldBe(expected);
        paged.ShouldBe(expected, "three pages of a stable order add up to the whole list");

        (await Store.ListLatestByLabelAsync(new LatestRunQuery { LabelKey = "contentId", Take = 0 })).ShouldBeEmpty();
        (await Store.ListLatestByLabelAsync(new LatestRunQuery { LabelKey = "contentId", Skip = 50 })).ShouldBeEmpty();
    }

    [Fact]
    public async Task ListLatestByLabelAsync_narrows_by_values_agent_kind_and_user_before_it_chooses_the_newest_run()
    {
        // The filter comes first: c-1's newest run belongs to another agent, but the question is about agent "alpha", so
        // c-1's answer is the newest run of alpha, not nothing and not the other agent's run.
        var alphaOld = await StartLabeledRunAsync(Labels(("contentId", "c-1")), minute: 1, agent: "alpha", userId: "ada");
        await StartLabeledRunAsync(Labels(("contentId", "c-1")), minute: 5, agent: "beta", userId: "ada");
        var alphaOther = await StartLabeledRunAsync(Labels(("contentId", "c-2")), minute: 3, agent: "alpha", userId: "bob");
        await StartLabeledRunAsync(Labels(("contentId", "c-3")), minute: 4, agent: "alpha", userId: "ada", kind: RunKind.Workflow);

        (await Store.ListLatestByLabelAsync(new LatestRunQuery { LabelKey = "contentId", AgentName = "alpha", Kind = RunKind.Agent }))
            .Select(static run => run.Id).ShouldBe([alphaOther, alphaOld]);

        (await Store.ListLatestByLabelAsync(new LatestRunQuery { LabelKey = "contentId", UserId = "ada", AgentName = "alpha", Kind = RunKind.Agent }))
            .ShouldHaveSingleItem().Id.ShouldBe(alphaOld);

        (await Store.ListLatestByLabelAsync(new LatestRunQuery { LabelKey = "contentId", LabelValues = ["c-2", "c-9"] }))
            .ShouldHaveSingleItem().Id.ShouldBe(alphaOther, "a value no run carries is absent, not an error");

        (await Store.ListLatestByLabelAsync(new LatestRunQuery { LabelKey = "noSuchKey" })).ShouldBeEmpty();
    }

    [Fact]
    public async Task ListLatestByLabelAsync_never_returns_the_runs_of_another_tenant()
    {
        AmbientTenant.TenantId = TenantA;
        await StartLabeledRunAsync(Labels(("contentId", "c-1")), RunStatus.Failed, minute: 1);
        var mine = await StartLabeledRunAsync(Labels(("contentId", "c-1")), RunStatus.Completed, minute: 2);

        // The other tenant's run is newer and carries the same label: it must neither replace mine nor appear.
        AmbientTenant.TenantId = TenantB;
        var theirs = await StartLabeledRunAsync(Labels(("contentId", "c-1")), RunStatus.Failed, minute: 9);

        AmbientTenant.TenantId = TenantA;
        (await Store.ListLatestByLabelAsync(new LatestRunQuery { LabelKey = "contentId" })).ShouldHaveSingleItem().Id.ShouldBe(mine);
        (await Store.ListLatestByLabelAsync(new LatestRunQuery { LabelKey = "contentId", LatestStatuses = [RunStatus.Failed] })).ShouldBeEmpty();

        AmbientTenant.TenantId = TenantB;
        (await Store.ListLatestByLabelAsync(new LatestRunQuery { LabelKey = "contentId", LatestStatuses = [RunStatus.Failed] }))
            .ShouldHaveSingleItem().Id.ShouldBe(theirs);

        // A query that names its own tenant reads that tenant, whatever the ambient one is.
        (await Store.ListLatestByLabelAsync(new LatestRunQuery { LabelKey = "contentId", TenantId = TenantA }))
            .ShouldHaveSingleItem().Id.ShouldBe(mine);
    }

    [Fact]
    public async Task ListLatestByLabelAsync_counts_root_runs_unless_asked_for_every_run()
    {
        // A child call carries the label of its root and starts after it. Counted, it would be the newest run of the value
        // every time.
        var root = await StartLabeledRunAsync(Labels(("contentId", "c-1")), RunStatus.Completed, minute: 1);
        var child = await StartLabeledRunAsync(Labels(("contentId", "c-1")), RunStatus.Failed, minute: 2, parentRunId: root);

        (await Store.ListLatestByLabelAsync(new LatestRunQuery { LabelKey = "contentId" }))
            .ShouldHaveSingleItem().Id.ShouldBe(root);

        (await Store.ListLatestByLabelAsync(new LatestRunQuery { LabelKey = "contentId", OnlyRootRuns = false }))
            .ShouldHaveSingleItem().Id.ShouldBe(child);
    }

    [Fact]
    public async Task ListLatestByLabelAsync_treats_characters_of_the_key_and_values_as_text()
    {
        var keys = new[] { "a\"b", "a.b", "$x", "it's", "x]", "[y", "a b", "a\\b", "100%", "key'; DROP TABLE runs; --", "$.team" };
        var ids = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var minute = 0;

        foreach (var key in keys)
        {
            minute++;

            // Two runs of one value: only the newer one may come back.
            await StartLabeledRunAsync(Labels((key, "it's \"a\" value")), RunStatus.Failed, minute: minute);
            ids[key] = await StartLabeledRunAsync(Labels((key, "it's \"a\" value")), RunStatus.Completed, minute: minute + 100);
        }

        await StartLabeledRunAsync(Labels(("team", "payments")), minute: 200);

        foreach (var key in keys)
        {
            (await Store.ListLatestByLabelAsync(new LatestRunQuery { LabelKey = key }))
                .ShouldHaveSingleItem($"the key {key}").Id.ShouldBe(ids[key]);

            (await Store.ListLatestByLabelAsync(new LatestRunQuery { LabelKey = key, LabelValues = ["it's \"a\" value", "x"], LatestStatuses = [RunStatus.Completed] }))
                .ShouldHaveSingleItem($"the key {key} with its value").Id.ShouldBe(ids[key]);
        }

        (await Store.ListLatestByLabelAsync(new LatestRunQuery { LabelKey = "te%" })).ShouldBeEmpty();
        (await Store.ListLatestByLabelAsync(new LatestRunQuery { LabelKey = "team", LabelValues = ["pay%"] })).ShouldBeEmpty();
    }

    [Fact]
    public async Task ListLatestByLabelAsync_treats_values_that_differ_in_letter_case_as_two_values()
    {
        var lower = await StartLabeledRunAsync(Labels(("contentId", "c-a")), minute: 1);
        var upper = await StartLabeledRunAsync(Labels(("contentId", "C-A")), minute: 2);
        var empty = await StartLabeledRunAsync(Labels(("contentId", string.Empty)), minute: 3);

        (await Store.ListLatestByLabelAsync(new LatestRunQuery { LabelKey = "contentId" }))
            .Select(static run => run.Id).ShouldBe([empty, upper, lower]);
    }

    [Fact]
    public async Task ListLatestByLabelAsync_breaks_a_tie_with_the_identifier_in_its_text_order_in_every_store()
    {
        // An identifier is ordered by its text everywhere: the first group of digits decides, then the next. SQL Server
        // orders a uniqueidentifier by its LAST six bytes first, so a tie broken with a plain identifier column picks another
        // run there. The two pairs below differ in the first group (the winner) and in the last bytes (the other order), and
        // the second pair puts the difference in a hex letter.
        var high = Guid.Parse("00000001-0000-0000-0000-000000000000");
        var low = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var letter = Guid.Parse("0000000a-0000-0000-0000-000000000000");
        var digit = Guid.Parse("00000009-0000-0000-0000-00000000000f");

        await StartLabeledRunAsync(Labels(("contentId", "c-1")), RunStatus.Failed, minute: 1, id: low);
        await StartLabeledRunAsync(Labels(("contentId", "c-1")), RunStatus.Completed, minute: 1, id: high);
        await StartLabeledRunAsync(Labels(("contentId", "c-2")), RunStatus.Completed, minute: 1, id: digit);
        await StartLabeledRunAsync(Labels(("contentId", "c-2")), RunStatus.Failed, minute: 1, id: letter);

        var latest = await Store.ListLatestByLabelAsync(new LatestRunQuery { LabelKey = "contentId" });

        // The runs of the two values start together, so the identifier orders them as well.
        latest.Select(static run => run.Id).ShouldBe([letter, high]);
    }

    [Fact]
    public async Task Label_keys_that_differ_only_in_a_trailing_space_are_two_keys()
    {
        // SQL Server ignores trailing spaces when it compares text, whatever the collation.
        var withSpace = await StartLabeledRunAsync(Labels(("team ", "x")), minute: 1);
        var without = await StartLabeledRunAsync(Labels(("team", "y")), minute: 2);

        (await Store.QueryRunsAsync(new RunQuery { Labels = [new RunLabelFilter { Key = "team" }] }))
            .ShouldHaveSingleItem().Id.ShouldBe(without);

        (await Store.QueryRunsAsync(new RunQuery { Labels = [new RunLabelFilter { Key = "team " }] }))
            .ShouldHaveSingleItem().Id.ShouldBe(withSpace);

        (await Store.QueryRunsAsync(new RunQuery { Labels = [new RunLabelFilter { Key = "team", Values = ["x"] }] })).ShouldBeEmpty();
        (await Store.QueryRunsAsync(new RunQuery { Labels = [new RunLabelFilter { Key = "team ", Values = ["y"] }] })).ShouldBeEmpty();

        (await Store.ListLatestByLabelAsync(new LatestRunQuery { LabelKey = "team" }))
            .ShouldHaveSingleItem().Id.ShouldBe(without);

        (await Store.ListLatestByLabelAsync(new LatestRunQuery { LabelKey = "team " }))
            .ShouldHaveSingleItem().Id.ShouldBe(withSpace);
    }

    [Fact]
    public async Task ListLatestByLabelAsync_keeps_values_that_differ_only_in_a_trailing_space_in_two_groups()
    {
        // Grouping pads the shorter text on SQL Server too, so "c-a" and "c-a " would share one group and one newest run.
        await StartLabeledRunAsync(Labels(("contentId", "c-a")), RunStatus.Failed, minute: 1);
        var plain = await StartLabeledRunAsync(Labels(("contentId", "c-a")), RunStatus.Completed, minute: 3);
        await StartLabeledRunAsync(Labels(("contentId", "c-a ")), RunStatus.Completed, minute: 2);
        var padded = await StartLabeledRunAsync(Labels(("contentId", "c-a ")), RunStatus.Failed, minute: 4);

        var latest = await Store.ListLatestByLabelAsync(new LatestRunQuery { LabelKey = "contentId" });

        latest.Select(static run => run.Id).ShouldBe([padded, plain]);

        (await Store.ListLatestByLabelAsync(new LatestRunQuery { LabelKey = "contentId", LabelValues = ["c-a "], LatestStatuses = [RunStatus.Failed] }))
            .ShouldHaveSingleItem().Id.ShouldBe(padded);
    }

    [Fact]
    public async Task Label_values_that_differ_only_in_unicode_normalization_are_two_values()
    {
        // "é" as one code point and as "e" with a combining accent look the same and are two texts.
        var composed = await StartLabeledRunAsync(Labels(("contentId", "caf\u00e9")), minute: 1);
        var decomposed = await StartLabeledRunAsync(Labels(("contentId", "cafe\u0301")), minute: 2);

        (await Store.QueryRunsAsync(new RunQuery { Labels = [new RunLabelFilter { Key = "contentId", Values = ["caf\u00e9"] }] }))
            .ShouldHaveSingleItem().Id.ShouldBe(composed);

        (await Store.QueryRunsAsync(new RunQuery { Labels = [new RunLabelFilter { Key = "contentId", Values = ["cafe\u0301"] }] }))
            .ShouldHaveSingleItem().Id.ShouldBe(decomposed);

        (await Store.ListLatestByLabelAsync(new LatestRunQuery { LabelKey = "contentId" }))
            .Select(static run => run.Id).ShouldBe([decomposed, composed]);

        (await Store.ListLatestByLabelAsync(new LatestRunQuery { LabelKey = "contentId", LabelValues = ["caf\u00e9"] }))
            .ShouldHaveSingleItem().Id.ShouldBe(composed);
    }

    [Fact]
    public async Task ListLatestByLabelAsync_reads_the_value_of_the_exact_key_when_a_run_carries_two_keys_that_differ_in_a_trailing_space()
    {
        // The padded key comes first in the labels of each run, so a lookup that ignores trailing spaces reads its value for
        // "team" and groups the two runs apart; the exact key gives both the value "a" and one group.
        var first = await StartLabeledRunAsync(Labels(("team ", "b"), ("team", "a")), RunStatus.Failed, minute: 1);
        var newest = await StartLabeledRunAsync(Labels(("team ", "c"), ("team", "a")), RunStatus.Completed, minute: 2);

        (await Store.ListLatestByLabelAsync(new LatestRunQuery { LabelKey = "team" }))
            .ShouldHaveSingleItem().Id.ShouldBe(newest);

        (await Store.ListLatestByLabelAsync(new LatestRunQuery { LabelKey = "team " }))
            .Select(static run => run.Id).ShouldBe([newest, first]);
    }
}
