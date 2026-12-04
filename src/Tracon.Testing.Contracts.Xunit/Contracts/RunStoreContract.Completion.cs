namespace Tracon.Testing.Contracts.Storage;

// The scenarios for completing a run and for the fields it carries: model overrides,
// attribution, continuation links, users and labels.
public abstract partial class RunStoreContract
{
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
}
