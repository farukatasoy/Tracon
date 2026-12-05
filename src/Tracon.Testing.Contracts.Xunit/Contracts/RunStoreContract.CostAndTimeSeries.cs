namespace Tracon.Testing.Contracts.Storage;

// The scenarios for the cost of a run, its recalculation, and the time series.
public abstract partial class RunStoreContract
{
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

    /// <summary>
    /// The marker that says a run's usage includes tokens another model spent is read back as it
    /// was written: <see langword="true"/>, <see langword="false"/> and <see langword="null"/> are
    /// three different facts, and recalculation reads the list, not the single row.
    /// </summary>
    /// <param name="includesOtherModels">The marker the run is completed with.</param>
    /// <returns>A task that completes when the check is done.</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task CompleteRunAsync_keeps_the_cost_marker_of_another_models_usage(bool? includesOtherModels)
    {
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId) with { ModelId = "gpt-x" });
        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Cost = new RunCost { Source = PricingSource.Unknown, IncludesOtherModels = includesOtherModels },
        });

        (await Store.GetRunAsync(runId))!.Cost!.IncludesOtherModels.ShouldBe(includesOtherModels);

        var listed = await Store.QueryRunsAsync(new RunQuery { TenantId = AmbientTenant.TenantId, OnlyRootRuns = false });
        listed.Single(run => run.Id == runId).Cost!.IncludesOtherModels.ShouldBe(includesOtherModels);
    }

    /// <summary>
    /// A cost recalculation writes every cost column, the marker too: the value it is given is the
    /// value read back, not the one the run was completed with.
    /// </summary>
    /// <param name="includesOtherModels">The marker the recalculated cost carries.</param>
    /// <returns>A task that completes when the check is done.</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task UpdateRunCostAsync_writes_the_cost_marker_of_another_models_usage(bool? includesOtherModels)
    {
        var runId = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(runId) with { ModelId = "gpt-x" });
        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            Cost = new RunCost { Source = PricingSource.Unknown, IncludesOtherModels = includesOtherModels is null ? true : !includesOtherModels },
        });

        await Store.UpdateRunCostAsync(runId, new RunCost
        {
            InputCost = 5m,
            Currency = "USD",
            Source = PricingSource.Configuration,
            IncludesOtherModels = includesOtherModels,
        }, AmbientTenant.TenantId);

        var cost = (await Store.GetRunAsync(runId))!.Cost!;

        cost.IncludesOtherModels.ShouldBe(includesOtherModels);
        cost.Total().ShouldBe(5m, "the marker is not a cost term");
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
}
