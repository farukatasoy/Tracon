namespace Tracon.Testing.Contracts.Storage;

// The scenarios for the run statistics summary and the experiment results.
public abstract partial class RunStoreContract
{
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
}
