namespace Tracon.Testing.Contracts.Storage;

// The scenarios for the token breakdown, cache counters and charges, and the exactness
// of every cost total.
public abstract partial class RunStoreContract
{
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
}
