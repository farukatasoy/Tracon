namespace Tracon.Testing.Contracts.Storage;

// The scenarios for run list filters, sorting and paging, and for run trees and sessions.
public abstract partial class RunStoreContract
{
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
    public async Task Query_filters_by_error_class()
    {
        var runIds = new Dictionary<RunErrorClass, Guid>();

        foreach (var errorClass in Enum.GetValues<RunErrorClass>())
        {
            var runId = TraconId.NewId();
            await FailRunAsync(runId, errorClass);
            runIds.Add(errorClass, runId);
        }

        foreach (var (errorClass, runId) in runIds)
        {
            var results = await Store.QueryRunsAsync(new RunQuery { ErrorClass = errorClass, Take = 200 });

            results.ShouldHaveSingleItem($"class {errorClass}").Id.ShouldBe(runId, $"class {errorClass}");
        }
    }

    [Fact]
    public async Task Query_for_the_unknown_error_class_includes_failed_runs_without_a_class_and_no_other_status()
    {
        // A row written before error classes existed has an error and no class; a failed row can also carry no error
        // at all. The statistics count both as Unknown, so the list has to return both.
        var unclassified = TraconId.NewId();
        await FailRunAsync(unclassified, errorClass: null);

        var errorless = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(errorless));
        await Store.CompleteRunAsync(new RunCompletion { RunId = errorless, Status = RunStatus.Failed, CompletedAt = DateTimeOffset.UtcNow });

        var unknown = TraconId.NewId();
        await FailRunAsync(unknown, RunErrorClass.Unknown);

        // None of these failed: a missing class on them is not an unknown failure.
        var completed = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(completed));
        await Store.CompleteRunAsync(new RunCompletion { RunId = completed, Status = RunStatus.Completed, CompletedAt = DateTimeOffset.UtcNow });

        var canceled = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(canceled));
        await Store.CompleteRunAsync(new RunCompletion { RunId = canceled, Status = RunStatus.Canceled, CompletedAt = DateTimeOffset.UtcNow });

        await Store.StartRunAsync(TestData.Run(TraconId.NewId()));

        var results = await Store.QueryRunsAsync(new RunQuery { ErrorClass = RunErrorClass.Unknown });

        results.Select(static run => run.Id).ShouldBe([unclassified, errorless, unknown], ignoreOrder: true);

        (await Store.QueryRunsAsync(new RunQuery { ErrorClass = RunErrorClass.Unknown, Statuses = [RunStatus.Completed] }))
            .ShouldBeEmpty();
    }

    [Fact]
    public async Task Query_applies_an_exclusive_start_upper_bound()
    {
        var bound = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        var before = TraconId.NewId();
        var atBound = TraconId.NewId();
        var after = TraconId.NewId();

        await Store.StartRunAsync(TestData.Run(before) with { StartedAt = bound.AddSeconds(-1) });
        await Store.StartRunAsync(TestData.Run(atBound) with { StartedAt = bound });
        await Store.StartRunAsync(TestData.Run(after) with { StartedAt = bound.AddSeconds(1) });

        var results = await Store.QueryRunsAsync(new RunQuery { StartedBefore = bound });

        results.ShouldHaveSingleItem().Id.ShouldBe(before);

        var window = await Store.QueryRunsAsync(new RunQuery
        {
            StartedAfter = bound.AddSeconds(-1),
            StartedBefore = bound.AddSeconds(1),
        });

        window.ShouldHaveSingleItem().Id.ShouldBe(atBound);
    }

    [Fact]
    public async Task Error_class_totals_of_the_statistics_match_the_runs_the_list_returns()
    {
        // The console links each error class of the statistics to the run list. The count it shows and the list it
        // opens have to agree: failed runs only, child runs included, the same start bound.
        var now = DateTimeOffset.UtcNow;
        var since = now.AddHours(-1);
        var root = TraconId.NewId();

        await FailRunAsync(root, RunErrorClass.ProviderError, now.AddMinutes(-10));
        var child = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(child) with { StartedAt = now.AddMinutes(-8), ParentRunId = root, RootRunId = root, Depth = 1 });
        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = child,
            Status = RunStatus.Failed,
            CompletedAt = now,
            Error = new RunError { Type = "upstream_error", Message = "boom", Class = RunErrorClass.ProviderError },
        });
        await FailRunAsync(TraconId.NewId(), RunErrorClass.ProviderError, since.AddMinutes(-5));
        await FailRunAsync(TraconId.NewId(), errorClass: null, now.AddMinutes(-7));

        var errorless = TraconId.NewId();
        await Store.StartRunAsync(TestData.Run(errorless) with { StartedAt = now.AddMinutes(-6) });
        await Store.CompleteRunAsync(new RunCompletion { RunId = errorless, Status = RunStatus.Failed, CompletedAt = now });

        var statistics = await Store.GetStatisticsAsync(new RunStatisticsQuery { StartedAfter = since });

        statistics.ByErrorClass.Select(static entry => (entry.Class, entry.TotalRuns)).ShouldBe(
            [(RunErrorClass.ProviderError, 2L), (RunErrorClass.Unknown, 2L)], ignoreOrder: true);

        foreach (var entry in statistics.ByErrorClass)
        {
            var listed = await Store.QueryRunsAsync(new RunQuery
            {
                ErrorClass = entry.Class,
                Statuses = [RunStatus.Failed],
                StartedAfter = since,
                OnlyRootRuns = false,
            });

            listed.Count.ShouldBe((int)entry.TotalRuns, $"class {entry.Class}");
        }
    }

    private async Task FailRunAsync(Guid runId, RunErrorClass? errorClass, DateTimeOffset? startedAt = null)
    {
        await Store.StartRunAsync(TestData.Run(runId) with { StartedAt = startedAt ?? DateTimeOffset.UtcNow });
        await Store.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = RunStatus.Failed,
            CompletedAt = DateTimeOffset.UtcNow,
            Error = new RunError { Type = "upstream_error", Message = "boom", Class = errorClass },
        });
    }

    [Fact]
    public async Task Nonexistent_run_returns_null()
        => (await Store.GetRunAsync(TraconId.NewId())).ShouldBeNull();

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
}
