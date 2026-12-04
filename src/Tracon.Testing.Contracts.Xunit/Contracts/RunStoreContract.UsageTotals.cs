namespace Tracon.Testing.Contracts.Storage;

// The scenarios for statistics breakdowns and for usage and cost summed across a run
// tree or kept apart by currency.
public abstract partial class RunStoreContract
{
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
}
