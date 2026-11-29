namespace Tracon.Core.UnitTests.Workflows;

/// <summary>
/// Which runs of a session count as open for <see cref="WorkflowEnqueueRunRequest.RejectIfSessionActive"/>: a run that waits
/// counts only while one of its requests is unanswered.
/// </summary>
public sealed class WorkflowSessionActivityTests
{
    private const string Tenant = "acme";
    private const string Session = "episode-7";
    private const string Workflow = "review";

    [Fact]
    public async Task A_waiting_run_with_one_request_answered_and_one_not_holds_the_session()
    {
        var rig = new Rig();
        var waiting = await rig.WaitingRunAsync(DateTimeOffset.UnixEpoch, "request-1", "request-2");

        await rig.AnswerAsync("request-1");

        var open = await rig.FindAsync();

        open.ShouldNotBeNull().Id.ShouldBe(waiting);
    }

    [Fact]
    public async Task A_waiting_run_whose_requests_are_all_answered_does_not_hold_the_session()
    {
        var rig = new Rig();

        await rig.WaitingRunAsync(DateTimeOffset.UnixEpoch, "request-1", "request-2");
        await rig.AnswerAsync("request-1");
        await rig.AnswerAsync("request-2");

        (await rig.FindAsync()).ShouldBeNull();
    }

    /// <summary>A run whose request rows were never written (no inbox, or the write failed) counts as waiting.</summary>
    [Fact]
    public async Task A_waiting_run_with_no_request_rows_holds_the_session()
    {
        var rig = new Rig();
        var waiting = await rig.WaitingRunAsync(DateTimeOffset.UnixEpoch);

        (await rig.FindAsync()).ShouldNotBeNull().Id.ShouldBe(waiting);
    }

    [Fact]
    public async Task Without_an_inbox_every_waiting_run_holds_the_session()
    {
        var rig = new Rig();
        var waiting = await rig.WaitingRunAsync(DateTimeOffset.UnixEpoch, "request-1");

        await rig.AnswerAsync("request-1");

        (await WorkflowSessionActivity.FindOpenRunAsync(rig.Runs, requests: null, Tenant, Session, TestContext.Current.CancellationToken))
            .ShouldNotBeNull().Id.ShouldBe(waiting);
    }

    /// <summary>
    /// More answered runs than one page hold: the open run behind them is still found, whether it is the oldest or the newest.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_open_run_behind_more_answered_runs_than_one_page_holds_is_found(bool theOpenRunIsTheOldest)
    {
        var rig = new Rig();
        var start = DateTimeOffset.UnixEpoch;
        var answered = 45;

        for (var index = 0; index < answered; index++)
        {
            var at = start.AddMinutes(index + 1);

            await rig.WaitingRunAsync(at, $"answered-{index}");
            await rig.AnswerAsync($"answered-{index}");
        }

        var open = await rig.WaitingRunAsync(theOpenRunIsTheOldest ? start : start.AddMinutes(answered + 10), "still-open");

        (await rig.FindAsync()).ShouldNotBeNull().Id.ShouldBe(open);
    }

    [Fact]
    public async Task A_session_whose_runs_all_ended_or_belong_to_another_tenant_is_free()
    {
        var rig = new Rig();

        await rig.RunAsync(RunStatus.Completed, DateTimeOffset.UnixEpoch);
        await rig.RunAsync(RunStatus.Failed, DateTimeOffset.UnixEpoch.AddMinutes(1));

        (await rig.FindAsync()).ShouldBeNull();
        (await WorkflowSessionActivity.FindOpenRunAsync(rig.Runs, rig.Requests, "globex", Session, TestContext.Current.CancellationToken)).ShouldBeNull();
    }

    /// <summary>The runs a session holds are read in the order of a run's life: a queued run is found before a waiting one.</summary>
    [Fact]
    public async Task A_queued_run_is_found_before_a_waiting_one()
    {
        var rig = new Rig();

        await rig.WaitingRunAsync(DateTimeOffset.UnixEpoch, "request-1");

        var queued = await rig.RunAsync(RunStatus.Queued, DateTimeOffset.UnixEpoch.AddMinutes(1));

        (await rig.FindAsync()).ShouldNotBeNull().Id.ShouldBe(queued);
    }

    private sealed class Rig
    {
        public Rig()
        {
            var tenants = new FixedTenantContext(Tenant);

            Runs = new InMemoryRunStore(tenantContext: tenants);
            Requests = new InMemoryWorkflowRequestStore(tenants);
        }

        public InMemoryRunStore Runs { get; }

        public InMemoryWorkflowRequestStore Requests { get; }

        public ValueTask<RunRecord?> FindAsync()
            => WorkflowSessionActivity.FindOpenRunAsync(Runs, Requests, Tenant, Session, TestContext.Current.CancellationToken);

        public async Task<Guid> RunAsync(RunStatus status, DateTimeOffset startedAt)
        {
            var id = TraconId.NewId();

            await Runs.StartRunAsync(
                new RunStartInfo
                {
                    RunId = id,
                    AgentName = Workflow,
                    Kind = RunKind.Workflow,
                    WorkflowName = Workflow,
                    Status = status,
                    StartedAt = startedAt,
                    TenantId = Tenant,
                    SessionId = Session,
                },
                TestContext.Current.CancellationToken);

            return id;
        }

        public async Task<Guid> WaitingRunAsync(DateTimeOffset startedAt, params string[] requestIds)
        {
            var id = await RunAsync(RunStatus.AwaitingInput, startedAt);

            if (requestIds.Length > 0)
            {
                await Requests.AddAsync(
                    [
                        .. requestIds.Select(requestId => new WorkflowRequestRecord
                        {
                            RunId = id,
                            RequestId = requestId,
                            SessionId = Session,
                            WorkflowName = Workflow,
                            EventSequence = 1,
                            RequestedAt = startedAt,
                            Status = WorkflowRequestStatus.Open,
                            TenantId = Tenant,
                        }),
                    ],
                    TestContext.Current.CancellationToken);
            }

            return id;
        }

        public async Task AnswerAsync(string requestId)
            => await Requests.MarkAnsweredAsync(Session, requestId, TraconId.NewId(), DateTimeOffset.UnixEpoch.AddDays(1), TestContext.Current.CancellationToken);
    }
}
