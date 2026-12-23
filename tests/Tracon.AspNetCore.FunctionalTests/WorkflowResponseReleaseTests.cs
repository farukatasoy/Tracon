using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Tests.Workflows;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.WorkflowResponseHarness;
using FakeModelProvider = Tracon.Testing.FakeModelProvider;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// The life cycle of a single-answer request's answer after it locked: an answer whose run was erased starts again when it
/// never reached the workflow, an administrator releases the ones that cannot, and a request whose time limit passed takes no
/// answer.
/// </summary>
/// <remarks>
/// <para>
/// The most expensive mistake here is applying a delivered answer, or running an approved tool, a second time. Each way there
/// is pinned: a recovery continuation that delivered the answer, a continuation whose delivery mark was lost, and a release
/// of a tool approval.
/// </para>
/// <para>
/// Erasure is the real data subject endpoint over SQLite: it is the only way the product removes a run row. The races are
/// made with a store that stops one side at its write until the other side has finished.
/// </para>
/// </remarks>
public sealed class WorkflowResponseReleaseTests
{
    /// <summary>A single-answer graph whose last step fails after it received a "yes": the answer is delivered, the run fails.</summary>
    private const string FailingFlow = "single-failing";

    /// <summary>The waiting run's two requests, one answer each.</summary>
    private const string TwoQuestions = TwoQuestionGraph.Name;

    /// <summary>A tool-approval graph whose step after the agent fails: the tool runs, then the run fails.</summary>
    private const string FailingApproval = "approval-then-fails";

    private const string AbandonAction = "workflow.response.abandoned";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_answer_whose_run_was_erased_before_it_reached_the_workflow_starts_it_again(bool queued)
    {
        using var database = new TempSqliteDatabase("release-erased-redrive");
        var subject = new MutableSubject();
        var harness = new WorkflowResponseHarness();
        await using var host = await StartAsync(harness, database, subject, runWorker: false);
        var (sourceId, requestId) = await RunToAwaitAsync(host, SingleFlow);
        var head = await QueueAnswerAsync(host, sourceId, requestId, approved: true);

        // The run never started: it is cancelled in the queue, then erased with its subject.
        await CancelRunAsync(host, head);
        await EraseRunsAsync(host, subject, head);

        Guid restarted;

        if (queued)
        {
            restarted = await QueueAnswerAsync(host, sourceId, requestId, approved: true);
            await QueuedWorkflowHarness.FinishWithWorkerAsync(host, restarted);
        }
        else
        {
            using var again = await RespondAsync(host, sourceId, new { requestId, approved = true });
            var frames = await FramesAsync(again);
            restarted = RunIdOf(frames);
            frames[^1].Event.ShouldBe("done");
        }

        restarted.ShouldNotBe(head);
        (await host.WaitForTerminalRunAsync(restarted)).Status.ShouldBe(RunStatus.Completed);
        (await AppliedRunsAsync(host)).ShouldBe([restarted], "the workflow takes the answer once");

        var records = await RecordsAsync(host, sourceId);

        records.Single(record => record.ResponseRunId == head).Status.ShouldBe(WorkflowResponseStatus.Abandoned);
        records.Single(record => record.ResponseRunId == restarted).Status.ShouldBe(WorkflowResponseStatus.Delivered);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_answer_a_recovery_continuation_delivered_is_never_applied_again(bool eraseTheContinuationToo)
    {
        using var database = new TempSqliteDatabase("release-continuation-delivered");
        var subject = new MutableSubject();
        var harness = new WorkflowResponseHarness();
        await using var host = await StartAsync(harness, database, subject, runWorker: false, resumeInterruptedRuns: true);
        var (sourceId, requestId) = await RunToAwaitAsync(host, SingleFlow);
        var head = await QueueAnswerAsync(host, sourceId, requestId, approved: true);

        // The first attempt is stopped before it did anything; the job continues it under a new run, which delivers the
        // answer under its own id.
        await CloseRunAsync(host, head, RunStatus.Canceled);
        await QueuedWorkflowHarness.FinishWithWorkerAsync(host, head);

        var continuation = (await AppliedRunsAsync(host)).ShouldHaveSingleItem();
        continuation.ShouldNotBe(head);
        (await host.WaitForTerminalRunAsync(continuation)).Status.ShouldBe(RunStatus.Completed);
        (await RecordsAsync(host, sourceId)).ShouldHaveSingleItem().Status
            .ShouldBe(WorkflowResponseStatus.Delivered, "the continuation's delivery is the record's delivery");

        await EraseRunsAsync(host, subject, eraseTheContinuationToo ? [head, continuation] : [head]);

        var runsBefore = (await WorkflowRunsAsync(host)).Count;

        using var again = await RespondAsync(host, sourceId, new { requestId, approved = true });

        again.StatusCode.ShouldBe(HttpStatusCode.Conflict, await ProblemTextAsync(again));
        (await again.Content.ReadAsStringAsync()).ShouldContain($"/api/workflows/runs/{sourceId}/responses/");
        (await WorkflowRunsAsync(host)).Count.ShouldBe(runsBefore, "the answer must not start a second time");
    }

    [Fact]
    public async Task An_erased_run_that_a_run_still_continues_is_not_started_again_even_when_the_delivery_was_never_recorded()
    {
        // A record written before the delivery of a continuation was recorded, or one whose mark was lost: it reads
        // Accepted although the continuation gave the workflow the answer. The continuation's row keeps it closed.
        using var database = new TempSqliteDatabase("release-continuation-unmarked");
        var subject = new MutableSubject();
        var harness = new WorkflowResponseHarness();
        await using var host = await StartAsync(harness, database, subject, runWorker: false);
        var (sourceId, requestId) = await RunToAwaitAsync(host, SingleFlow);
        var head = await QueueAnswerAsync(host, sourceId, requestId, approved: true);

        await CancelRunAsync(host, head);
        await PlantContinuationAsync(host, sourceId, head, RunStatus.Completed);
        await EraseRunsAsync(host, subject, head);
        (await RecordsAsync(host, sourceId)).ShouldHaveSingleItem().Status.ShouldBe(WorkflowResponseStatus.Accepted);

        var runsBefore = (await WorkflowRunsAsync(host)).Count;

        using var again = await RespondAsync(host, sourceId, new { requestId, approved = true });

        again.StatusCode.ShouldBe(HttpStatusCode.Conflict, await ProblemTextAsync(again));
        (await WorkflowRunsAsync(host)).Count.ShouldBe(runsBefore);
    }

    [Fact]
    public async Task A_delivered_answer_whose_run_was_erased_stays_closed_until_an_administrator_releases_it()
    {
        using var database = new TempSqliteDatabase("release-erased-delivered");
        var subject = new MutableSubject();
        var harness = new WorkflowResponseHarness();
        await using var host = await StartAsync(harness, database, subject);
        var (sourceId, requestId) = await RunToAwaitAsync(host, SingleFlow);

        using var first = await RespondAsync(host, sourceId, new { requestId, approved = true });
        var head = RunIdOf(await FramesAsync(first));
        (await host.WaitForTerminalRunAsync(head)).Status.ShouldBe(RunStatus.Completed);
        await EraseRunsAsync(host, subject, head);

        using var again = await RespondAsync(host, sourceId, new { requestId, approved = true });
        again.StatusCode.ShouldBe(HttpStatusCode.Conflict, await ProblemTextAsync(again));

        using var released = await AbandonAsync(host, sourceId, head);
        released.StatusCode.ShouldBe(HttpStatusCode.OK, await released.Content.ReadAsStringAsync());

        using var other = await RespondAsync(host, sourceId, new { requestId, approved = false });
        (await FramesAsync(other))[^1].Event.ShouldBe("done");
    }

    [Fact]
    public async Task Releasing_an_answer_whose_run_failed_after_it_delivered_reopens_the_request_and_is_audited()
    {
        using var database = new TempSqliteDatabase("release-delivered-failed");
        var harness = new WorkflowResponseHarness();
        await using var host = await StartAsync(harness, database, new MutableSubject());
        var (sourceId, requestId) = await RunToAwaitAsync(host, FailingFlow);

        using var first = await RespondAsync(host, sourceId, new { requestId, approved = true });
        var head = RunIdOf(await FramesAsync(first));
        (await host.WaitForTerminalRunAsync(head)).Status.ShouldBe(RunStatus.Failed);
        (await RecordsAsync(host, sourceId)).ShouldHaveSingleItem().Status.ShouldBe(WorkflowResponseStatus.Delivered);

        // Locked: the run wrote a checkpoint, so the same answer only follows it, and another one is refused.
        using var opposite = await RespondAsync(host, sourceId, new { requestId, approved = false });
        opposite.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await InboxAsync(host, "state=pending")).ShouldBeEmpty("the request reads as answered");

        using var released = await AbandonAsync(host, sourceId, head, reason: "  the payment step was down  ");

        released.StatusCode.ShouldBe(HttpStatusCode.OK, await released.Content.ReadAsStringAsync());
        var body = await TraconTestHost.ReadJsonAsync(released);
        body.GetProperty("responseRunId").GetGuid().ShouldBe(head);
        body.GetProperty("status").GetString().ShouldBe("Abandoned");

        (await InboxAsync(host, "state=pending")).ShouldHaveSingleItem().GetProperty("requestId").GetString().ShouldBe(requestId);

        var entry = (await AbandonEntriesAsync(host)).ShouldHaveSingleItem();
        var after = JsonDocument.Parse(entry.After!).RootElement;
        after.GetProperty("sourceRunId").GetGuid().ShouldBe(sourceId);
        after.GetProperty("requestId").GetString().ShouldBe(requestId);
        after.GetProperty("responseRunId").GetGuid().ShouldBe(head);
        after.GetProperty("answerStatus").GetString().ShouldBe("Delivered");
        after.GetProperty("chainState").GetString().ShouldBe("Failed");
        after.GetProperty("reason").GetString().ShouldBe("the payment step was down");

        using var answered = await RespondAsync(host, sourceId, new { requestId, approved = false });
        var frames = await FramesAsync(answered);
        (await host.WaitForTerminalRunAsync(RunIdOf(frames))).Status.ShouldBe(RunStatus.Completed);
        (await RespondEntriesAsync(host)).Count.ShouldBe(2);

        using var verified = await host.Client.GetAsync(new Uri("/tracon/api/audit/verify", UriKind.Relative));
        (await TraconTestHost.ReadJsonAsync(verified)).GetProperty("status").GetString().ShouldBe("Valid");
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("running")]
    [InlineData("queued")]
    [InlineData("waiting")]
    public async Task A_release_is_refused_while_the_answers_work_is_going_on_or_done(string state)
    {
        var queuedOnly = string.Equals(state, "queued", StringComparison.Ordinal);
        var running = string.Equals(state, "running", StringComparison.Ordinal);
        var waiting = string.Equals(state, "waiting", StringComparison.Ordinal);
        var harness = new WorkflowResponseHarness();
        await using var host = await StartAsync(harness, database: null, subject: null, runWorker: !queuedOnly);
        var (sourceId, requestId) = waiting
            ? await RunToFirstOfTwoAsync(host)
            : await RunToAwaitAsync(host, running ? SlowFlow : SingleFlow);

        Guid head;
        Task<HttpResponseMessage>? streaming = null;

        if (queuedOnly)
        {
            head = await QueueAnswerAsync(host, sourceId, requestId, approved: true);
        }
        else
        {
            streaming = RespondAsync(host, sourceId, new { requestId, approved = true });

            if (running)
            {
                await harness.Parked.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
            else
            {
                await FramesAsync(await streaming);
            }

            head = (await RecordsAsync(host, sourceId)).ShouldHaveSingleItem().ResponseRunId;
        }

        if (waiting)
        {
            (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(head))!.Status.ShouldBe(RunStatus.AwaitingInput);
        }

        using var refused = await AbandonAsync(host, sourceId, head);

        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict, await refused.Content.ReadAsStringAsync());
        (await RecordsAsync(host, sourceId)).ShouldHaveSingleItem().Status.ShouldNotBe(WorkflowResponseStatus.Abandoned);
        (await AbandonEntriesAsync(host)).ShouldBeEmpty();

        if (running)
        {
            harness.Gate.SetResult();
            await FramesAsync(await streaming!);
        }
    }

    [Fact]
    public async Task A_release_of_a_branch_answer_is_refused_because_it_holds_no_claim()
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await StartAsync(harness, database: null, subject: null);
        var (sourceId, requestId) = await RunToAwaitAsync(host, BranchFlow);

        using var first = await RespondAsync(host, sourceId, new { requestId, approved = true });
        var head = RunIdOf(await FramesAsync(first));

        using var refused = await AbandonAsync(host, sourceId, head);

        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict, await refused.Content.ReadAsStringAsync());
        (await refused.Content.ReadAsStringAsync()).ShouldContain("holds no claim");
    }

    [Fact]
    public async Task A_release_is_refused_when_the_waiting_run_no_longer_waits()
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await StartAsync(harness, database: null, subject: null, runWorker: false);
        var (sourceId, requestId) = await RunToAwaitAsync(host, SingleFlow);
        var head = await QueueAnswerAsync(host, sourceId, requestId, approved: true);
        await CancelRunAsync(host, head);
        await CancelRunAsync(host, sourceId);

        using var refused = await AbandonAsync(host, sourceId, head);

        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict, await refused.Content.ReadAsStringAsync());
        (await refused.Content.ReadAsStringAsync()).ShouldContain("No run can take a new answer");
    }

    [Fact]
    public async Task An_answer_the_run_does_not_have_and_another_tenants_answer_are_404()
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await StartAsync(harness, database: null, subject: null, tenancy: true);
        var (sourceId, requestId) = await RunToAwaitAsync(host, SingleFlow, "alpha");
        var (otherSource, _) = await RunToAwaitAsync(host, SingleFlow, "alpha");

        using var first = await RespondAsync(host, sourceId, new { requestId, approved = true }, "alpha");
        var head = RunIdOf(await FramesAsync(first));

        using var unknown = await AbandonAsync(host, sourceId, Guid.NewGuid(), tenant: "alpha");
        using var wrongSource = await AbandonAsync(host, otherSource, head, tenant: "alpha");
        using var otherTenant = await AbandonAsync(host, sourceId, head, tenant: "beta");

        unknown.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        wrongSource.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        otherTenant.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // The record is there, and its own tenant's release is judged on it.
        using var own = await AbandonAsync(host, sourceId, head, tenant: "alpha");
        own.StatusCode.ShouldBe(HttpStatusCode.Conflict, await own.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_denied_caller_gets_404_and_a_caller_without_the_admin_role_403()
    {
        var gate = new SwitchableRunGate();
        var harness = new WorkflowResponseHarness();
        await using var host = await StartAsync(
            harness,
            database: null,
            subject: null,
            runWorker: false,
            configureServices: services => services.AddSingleton<IRunAuthorizationHandler>(gate));
        var (sourceId, requestId) = await RunToAwaitAsync(host, SingleFlow);
        var head = await QueueAnswerAsync(host, sourceId, requestId, approved: true);
        await CancelRunAsync(host, head);
        gate.Deny = true;

        using var denied = await AbandonAsync(host, sourceId, head);

        denied.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        gate.LastAsked.ShouldNotBeNull().ShouldSatisfyAllConditions(
            static asked => asked.Access.ShouldBe(RunAccess.Cancel, "a release starts no run"),
            asked => asked.RunId.ShouldBe(sourceId));
        (await RecordsAsync(host, sourceId)).ShouldHaveSingleItem().Status.ShouldBe(WorkflowResponseStatus.Accepted);

        await using var roles = await StartAsync(
            new WorkflowResponseHarness(),
            database: null,
            subject: null,
            configureServices: static services => TestAuthenticationHandler.Add(services)
                .AddAuthorizationBuilder()
                .AddPolicy(TraconPolicies.Admin, static policy => policy.RequireAssertion(static _ => false)));

        using var forbidden = await AbandonAsync(roles, Guid.NewGuid(), Guid.NewGuid());

        forbidden.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_release_that_cannot_be_audited_changes_nothing()
    {
        var audit = new HookedAuditLog { Fail = true };
        var harness = new WorkflowResponseHarness();
        await using var host = await StartAsync(
            harness,
            database: null,
            subject: null,
            runWorker: false,
            configureServices: services => services.AddSingleton<IAuditLog>(audit));
        var (sourceId, requestId) = await RunToAwaitAsync(host, SingleFlow);
        var head = await QueueAnswerAsync(host, sourceId, requestId, approved: true);
        await CancelRunAsync(host, head);

        await Should.ThrowAsync<TraconException>(async () => await AbandonAsync(host, sourceId, head));

        (await RecordsAsync(host, sourceId)).ShouldHaveSingleItem().Status.ShouldBe(WorkflowResponseStatus.Accepted);
        (await InboxAsync(host, "state=answered")).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_caller_who_goes_away_after_the_audit_entry_leaves_the_release_finished()
    {
        using var caller = new CancellationTokenSource();
        var audit = new HookedAuditLog { AfterAbandonEntry = () => caller.Cancel() };
        var harness = new WorkflowResponseHarness();
        await using var host = await StartAsync(
            harness,
            database: null,
            subject: null,
            runWorker: false,
            configureServices: services => services.AddSingleton<IAuditLog>(audit));
        var (sourceId, requestId) = await RunToAwaitAsync(host, SingleFlow);
        var head = await QueueAnswerAsync(host, sourceId, requestId, approved: true);
        await CancelRunAsync(host, head);
        var source = (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(sourceId))!;

        await using var scope = host.Services.CreateAsyncScope();
        var released = await scope.ServiceProvider.GetRequiredService<WorkflowResponseRelease>()
            .ReleaseAsync(source, head, reason: null, caller.Token);

        caller.IsCancellationRequested.ShouldBeTrue();
        released.Status.ShouldBe(WorkflowResponseStatus.Abandoned);
        (await RecordsAsync(host, sourceId)).ShouldHaveSingleItem().Status.ShouldBe(WorkflowResponseStatus.Abandoned);
        (await InboxAsync(host, "state=pending")).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_release_that_wins_the_race_with_a_repeat_of_the_answer_leaves_one_new_run()
    {
        var store = new GatedResponseStore();
        var (host, sourceId, requestId, head) = await LockedAnswerAsync(store);
        await using var _ = host;
        var before = (await WorkflowRunsAsync(host)).Count;

        // The repeat is stopped between reading the record and replacing it; the release happens in that window.
        store.StopReplace = true;
        var repeat = RespondAsync(host, sourceId, new { requestId, approved = true });
        await store.ReplaceReached.Task.WaitAsync(TimeSpan.FromSeconds(30));

        using var released = await AbandonAsync(host, sourceId, head);
        released.StatusCode.ShouldBe(HttpStatusCode.OK, await released.Content.ReadAsStringAsync());
        store.OpenReplace.SetResult();

        using var answered = await repeat;
        var started = RunIdOf(await FramesAsync(answered));
        (await host.WaitForTerminalRunAsync(started)).Status.ShouldBe(RunStatus.Completed);

        (await AppliedRunsAsync(host)).ShouldBe([started]);
        var opened = (await WorkflowRunsAsync(host)).Count - before;
        opened.ShouldBe(2, "the re-drive's run, closed unused, and the run that does the work");
        (await RecordsAsync(host, sourceId)).Single(record => record.ResponseRunId != head).ResponseRunId.ShouldBe(started);
    }

    [Fact]
    public async Task A_release_that_loses_the_race_with_a_repeat_of_the_answer_is_409()
    {
        var store = new GatedResponseStore();
        var (host, sourceId, requestId, head) = await LockedAnswerAsync(store);
        await using var _ = host;

        // The release passed its checks and its audit entry; the repeat replaces the record before the release abandons it.
        store.StopAbandon = true;
        var release = AbandonAsync(host, sourceId, head);
        await store.AbandonReached.Task.WaitAsync(TimeSpan.FromSeconds(30));

        using var repeat = await RespondAsync(host, sourceId, new { requestId, approved = true });
        var restarted = RunIdOf(await FramesAsync(repeat));
        store.OpenAbandon.SetResult();

        using var refused = await release;
        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict, await refused.Content.ReadAsStringAsync());
        (await host.WaitForTerminalRunAsync(restarted)).Status.ShouldBe(RunStatus.Completed);
        (await AppliedRunsAsync(host)).ShouldBe([restarted]);
    }

    [Fact]
    public async Task Of_two_administrators_releasing_at_once_one_releases_and_the_other_gets_409()
    {
        var store = new GatedResponseStore { AbandonBarrier = 2 };
        var (host, sourceId, _, head) = await LockedAnswerAsync(store);
        await using var disposal = host;

        var responses = await Task.WhenAll(AbandonAsync(host, sourceId, head), AbandonAsync(host, sourceId, head));

        responses.Select(static response => response.StatusCode).ShouldBe(
            [HttpStatusCode.OK, HttpStatusCode.Conflict], ignoreOrder: true);

        // Each release that passed its checks wrote its entry before it tried: the trail records the attempts.
        (await AbandonEntriesAsync(host)).Count.ShouldBe(2);

        foreach (var response in responses)
        {
            response.Dispose();
        }
    }

    [Fact]
    public async Task A_tool_approval_the_workflow_received_is_never_released()
    {
        var calls = new int[1];
        await using var host = await StartToolHostAsync(calls);
        var waiting = await ToolApprovalWorkflowHost.RunToApprovalAsync(host, FailingApproval);

        // The run fails after the tool ran: the record says the workflow received the approval.
        var head = await ApproveAndFailAsync(host, waiting);
        calls[0].ShouldBe(1);
        (await RecordsAsync(host, waiting.Run.Id)).ShouldHaveSingleItem().Status.ShouldBe(WorkflowResponseStatus.Delivered);

        using var refused = await AbandonAsync(host, waiting.Run.Id, head);

        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict, await refused.Content.ReadAsStringAsync());
        calls[0].ShouldBe(1);
    }

    [Theory]
    [InlineData(false, HttpStatusCode.OK)]
    [InlineData(true, HttpStatusCode.Conflict)]
    public async Task An_unrecorded_tool_approval_is_released_only_when_no_continuation_carried_it(bool continued, HttpStatusCode expected)
    {
        var calls = new int[1];
        await using var host = await StartToolHostAsync(calls, static services =>
            services.Configure<TraconSchedulingOptions>(static options => options.RunWorker = false));
        var waiting = await ToolApprovalWorkflowHost.RunToApprovalAsync(host, ToolApprovalWorkflowHost.CodeApproval);

        using var queued = await QueuedWorkflowHarness.PostAsync(
            host, $"/api/workflows/runs/{waiting.Run.Id}/respond", new { requestId = waiting.RequestId, approved = true });
        var head = await QueuedWorkflowHarness.AcceptedRunIdAsync(queued);
        await CancelRunAsync(host, head);

        if (continued)
        {
            await PlantContinuationAsync(host, waiting.Run.Id, head, RunStatus.Failed);
        }

        using var response = await AbandonAsync(host, waiting.Run.Id, head);

        response.StatusCode.ShouldBe(expected, await response.Content.ReadAsStringAsync());
        calls[0].ShouldBe(0);

        if (!continued)
        {
            // Never delivered: the request takes the other decision, and the tool never ran.
            using var deny = await ToolApprovalWorkflowHost.RespondAsync(host, waiting, new { approved = false });
            deny.StatusCode.ShouldBe(HttpStatusCode.OK, await deny.Content.ReadAsStringAsync());
            (await host.WaitForTerminalRunAsync(await ToolApprovalWorkflowHost.ReadRunIdAsync(deny))).Status
                .ShouldNotBe(RunStatus.Running);
            calls[0].ShouldBe(0);
        }
    }

    [Theory]
    [InlineData(RunStatus.Running)]
    [InlineData(RunStatus.AwaitingInput)]
    [InlineData(RunStatus.Completed)]
    public async Task An_older_continuation_that_works_or_worked_keeps_the_answer_closed(RunStatus older)
    {
        // Two workers continued the same stopped run: the first lost its lease while it was alive. The newer one failed.
        var harness = new WorkflowResponseHarness();
        await using var host = await StartAsync(harness, database: null, subject: null, runWorker: false);
        var (sourceId, requestId) = await RunToAwaitAsync(host, SingleFlow);
        var head = await QueueAnswerAsync(host, sourceId, requestId, approved: true);
        await CancelRunAsync(host, head);
        await PlantContinuationAsync(host, sourceId, head, older);
        await PlantContinuationAsync(host, sourceId, head, RunStatus.Failed);
        var before = (await WorkflowRunsAsync(host)).Count;

        using var refused = await AbandonAsync(host, sourceId, head);
        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict, await refused.Content.ReadAsStringAsync());

        // The same answer again follows it, and starts nothing beside it.
        (await QueueAnswerAsync(host, sourceId, requestId, approved: true)).ShouldBe(head);
        (await WorkflowRunsAsync(host)).Count.ShouldBe(before);
    }

    [Fact]
    public async Task A_released_tool_approval_cannot_be_resumed_into_the_call_it_approved()
    {
        // Only an approval that never reached the workflow is released, so its run wrote no checkpoint to resume from.
        var calls = new int[1];
        await using var host = await StartToolHostAsync(calls, static services =>
            services.Configure<TraconSchedulingOptions>(static options => options.RunWorker = false));
        var waiting = await ToolApprovalWorkflowHost.RunToApprovalAsync(host, ToolApprovalWorkflowHost.CodeApproval);
        var head = await QueueApprovalAsync(host, waiting);
        await CancelRunAsync(host, head);
        using var released = await AbandonAsync(host, waiting.Run.Id, head);
        released.StatusCode.ShouldBe(HttpStatusCode.OK, await released.Content.ReadAsStringAsync());

        using var resume = await host.Client.PostAsync(new Uri($"/tracon/api/workflows/runs/{head}/resume", UriKind.Relative), null);

        resume.StatusCode.ShouldBe(HttpStatusCode.BadRequest, await resume.Content.ReadAsStringAsync());
        (await resume.Content.ReadAsStringAsync()).ShouldContain("has no checkpoint");
        calls[0].ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_tool_approval_whose_run_was_erased_is_neither_run_again_nor_released(bool deliveryRecordLost)
    {
        using var database = new TempSqliteDatabase("release-tool-erased");
        var subject = new MutableSubject();
        var calls = new int[1];
        await using var host = await StartToolHostAsync(
            calls,
            services => services.AddSingleton<IDataSubjectResolver>(subject),
            builder =>
            {
                builder.UseSqlite(database.ConnectionString);

                if (deliveryRecordLost)
                {
                    LoseDeliveryRecords(builder);
                }
            });
        var waiting = await ToolApprovalWorkflowHost.RunToApprovalAsync(host, ToolApprovalWorkflowHost.CodeApproval);

        using var approve = await ToolApprovalWorkflowHost.RespondAsync(host, waiting, new { approved = true });
        var head = await ToolApprovalWorkflowHost.ReadRunIdAsync(approve);
        (await host.WaitForTerminalRunAsync(head)).Status.ShouldBe(RunStatus.Completed);
        calls[0].ShouldBe(1);
        await EraseRunsAsync(host, subject, head);

        using var again = await ToolApprovalWorkflowHost.RespondAsync(host, waiting, new { approved = true });

        again.StatusCode.ShouldBe(HttpStatusCode.Conflict, "the call may have run; the same approval must not run it again");
        calls[0].ShouldBe(1);

        using var released = await AbandonAsync(host, waiting.Run.Id, head);

        released.StatusCode.ShouldBe(HttpStatusCode.Conflict, "nothing can show that the call did not run");
    }

    [Fact]
    public async Task A_tool_approval_whose_run_was_erased_before_it_started_stays_closed()
    {
        // It never ran, but nothing that survives the erasure can say so: the same rule as for one that did.
        using var database = new TempSqliteDatabase("release-tool-erased-queued");
        var subject = new MutableSubject();
        var calls = new int[1];
        await using var host = await StartToolHostAsync(
            calls,
            services =>
            {
                services.AddSingleton<IDataSubjectResolver>(subject);
                services.Configure<TraconSchedulingOptions>(static options => options.RunWorker = false);
            },
            builder => builder.UseSqlite(database.ConnectionString));
        var waiting = await ToolApprovalWorkflowHost.RunToApprovalAsync(host, ToolApprovalWorkflowHost.CodeApproval);
        var head = await QueueApprovalAsync(host, waiting);
        await CancelRunAsync(host, head);
        await EraseRunsAsync(host, subject, head);

        using var again = await ToolApprovalWorkflowHost.RespondAsync(host, waiting, new { approved = true });
        using var released = await AbandonAsync(host, waiting.Run.Id, head);

        again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        released.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        calls[0].ShouldBe(0);
    }

    [Fact]
    public async Task A_tool_approval_whose_run_started_answering_is_not_released_when_its_delivery_record_was_lost()
    {
        var calls = new int[1];
        await using var host = await StartToolHostAsync(calls, configureTracon: LoseDeliveryRecords);
        var waiting = await ToolApprovalWorkflowHost.RunToApprovalAsync(host, FailingApproval);
        var head = await ApproveAndFailAsync(host, waiting);
        calls[0].ShouldBe(1);
        (await RecordsAsync(host, waiting.Run.Id)).ShouldHaveSingleItem().Status.ShouldBe(WorkflowResponseStatus.Accepted);

        using var refused = await AbandonAsync(host, waiting.Run.Id, head);

        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict, await refused.Content.ReadAsStringAsync());
        calls[0].ShouldBe(1);
    }

    [Fact]
    public async Task A_tool_approval_whose_run_started_answering_is_not_run_again_when_its_delivery_record_was_lost()
    {
        var calls = new int[1];
        await using var host = await StartToolHostAsync(calls, configureTracon: LoseDeliveryRecords);
        var waiting = await ToolApprovalWorkflowHost.RunToApprovalAsync(host, FailingApproval);
        var head = await ApproveAndFailAsync(host, waiting);
        calls[0].ShouldBe(1);

        using var again = await ToolApprovalWorkflowHost.RespondAsync(host, waiting, new { approved = true });

        (await ToolApprovalWorkflowHost.ReadRunIdAsync(again)).ShouldBe(head, "the same approval follows the run it started");
        calls[0].ShouldBe(1);
    }

    [Fact]
    public async Task A_tool_approval_whose_queued_run_never_started_is_started_again()
    {
        // The positive control: the run's history holds only its closing event, so nothing can have run.
        var calls = new int[1];
        await using var host = await StartToolHostAsync(
            calls,
            static services => services.Configure<TraconSchedulingOptions>(static options => options.RunWorker = false));
        var waiting = await ToolApprovalWorkflowHost.RunToApprovalAsync(host, ToolApprovalWorkflowHost.CodeApproval);
        var head = await QueueApprovalAsync(host, waiting);
        await CancelRunAsync(host, head);

        using var again = await ToolApprovalWorkflowHost.RespondAsync(host, waiting, new { approved = true });
        var restarted = await ToolApprovalWorkflowHost.ReadRunIdAsync(again);

        restarted.ShouldNotBe(head);
        (await host.WaitForTerminalRunAsync(restarted)).Status.ShouldBe(RunStatus.Completed);
        calls[0].ShouldBe(1);
    }

    [Fact]
    public async Task A_delivered_tool_approval_whose_checkpoints_are_gone_is_not_run_again()
    {
        var calls = new int[1];
        var taken = new HashSet<Guid>();
        await using var host = await StartToolHostAsync(calls, configureTracon: builder => HideCheckpointsOf(builder, taken));
        var waiting = await ToolApprovalWorkflowHost.RunToApprovalAsync(host, FailingApproval);
        var head = await ApproveAndFailAsync(host, waiting);
        calls[0].ShouldBe(1);
        (await RecordsAsync(host, waiting.Run.Id)).ShouldHaveSingleItem().Status.ShouldBe(WorkflowResponseStatus.Delivered);
        taken.Add(head);

        using var again = await ToolApprovalWorkflowHost.RespondAsync(host, waiting, new { approved = true });

        (await ToolApprovalWorkflowHost.ReadRunIdAsync(again)).ShouldBe(head);
        calls[0].ShouldBe(1);
    }

    [Fact]
    public async Task A_tool_approval_delivered_by_a_continuation_that_was_erased_is_not_run_again()
    {
        using var database = new TempSqliteDatabase("release-tool-continuation-erased");
        var subject = new MutableSubject();
        var calls = new int[1];
        await using var host = await StartToolHostAsync(
            calls,
            services =>
            {
                services.AddSingleton<IDataSubjectResolver>(subject);
                services.Configure<TraconSchedulingOptions>(static options => options.RunWorker = false);
            },
            builder =>
            {
                builder.UseSqlite(database.ConnectionString);
                builder.UseWorkflows(static options =>
                {
                    options.ResumeInterruptedRuns = true;
                    options.MaxResumeAttempts = 1;
                });
            });
        var waiting = await ToolApprovalWorkflowHost.RunToApprovalAsync(host, ToolApprovalWorkflowHost.CodeApproval);
        var head = await QueueApprovalAsync(host, waiting);
        await CloseRunAsync(host, head, RunStatus.Canceled);
        await QueuedWorkflowHarness.FinishWithWorkerAsync(host, head);
        var continuation = (await AppliedRunsAsync(host)).ShouldHaveSingleItem();
        (await host.WaitForTerminalRunAsync(continuation)).Status.ShouldBe(RunStatus.Completed);
        calls[0].ShouldBe(1);
        await EraseRunsAsync(host, subject, continuation);

        using var again = await ToolApprovalWorkflowHost.RespondAsync(host, waiting, new { approved = true });

        (await ToolApprovalWorkflowHost.ReadRunIdAsync(again)).ShouldBe(head);
        calls[0].ShouldBe(1);
    }

    [Fact]
    public async Task A_queued_tool_approval_that_ran_while_no_write_of_its_run_arrived_is_not_run_again()
    {
        // The call ran and the job ended, but the run's start, events, delivery record and closing write were all refused.
        var away = false;
        var calls = new int[1];
        await using var host = await StartToolHostAsync(
            calls,
            static services => services.Configure<TraconSchedulingOptions>(static options => options.RunWorker = false),
            RefuseWrites(
                () => away,
                nameof(IRunStore.StartRunAsync),
                nameof(IRunStore.PromoteQueuedRunAsync),
                nameof(IRunStore.AppendEventAsync),
                nameof(IRunStore.AppendEventsAsync),
                nameof(IRunStore.CompleteRunAsync)));
        var waiting = await ToolApprovalWorkflowHost.RunToApprovalAsync(host, ToolApprovalWorkflowHost.CodeApproval);
        var head = await QueueApprovalAsync(host, waiting);
        away = true;
        await QueuedWorkflowHarness.FinishWithWorkerAsync(host, head);
        away = false;
        calls[0].ShouldBe(1);
        (await StatusOfAsync(host, head)).ShouldBe(RunStatus.Queued, "the premise: nothing of the run arrived");

        var again = await QueueApprovalAsync(host, waiting);
        await RunQueuedWorkAsync(host, again);

        calls[0].ShouldBe(1);
        again.ShouldBe(head);

        using var released = await AbandonAsync(host, waiting.Run.Id, head);

        released.StatusCode.ShouldBe(HttpStatusCode.Conflict, await released.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_tool_approval_whose_run_recorded_nothing_and_was_closed_from_outside_is_not_run_again()
    {
        // The call ran, the engine's events did not arrive and the process went away; the closing event was then written
        // by someone else, as the first event of the run.
        var away = false;
        var calls = new int[1];
        await using var host = await StartToolHostAsync(
            calls,
            static services => services.Configure<TraconSchedulingOptions>(static options => options.RunWorker = false),
            RefuseWrites(
                () => away,
                nameof(IRunStore.AppendEventAsync),
                nameof(IRunStore.AppendEventsAsync),
                nameof(IRunStore.CompleteRunAsync)));
        var waiting = await ToolApprovalWorkflowHost.RunToApprovalAsync(host, ToolApprovalWorkflowHost.CodeApproval);
        away = true;
        using var approve = await ToolApprovalWorkflowHost.RespondAsync(host, waiting, new { approved = true });
        var head = await ToolApprovalWorkflowHost.ReadRunIdAsync(approve);
        away = false;
        calls[0].ShouldBe(1);
        (await StatusOfAsync(host, head)).ShouldBe(RunStatus.Running, "the premise: the run was never closed");
        await CloseFromOutsideAsync(host, head, RunStatus.Failed);

        // Its run stopped and no job carries it, so a queued repeat has nothing to accept.
        using var again = await QueuedWorkflowHarness.PostAsync(
            host, $"/api/workflows/runs/{waiting.Run.Id}/respond", new { requestId = waiting.RequestId, approved = true });

        again.StatusCode.ShouldBe(HttpStatusCode.Conflict, await again.Content.ReadAsStringAsync());
        calls[0].ShouldBe(1);

        using var released = await AbandonAsync(host, waiting.Run.Id, head);

        released.StatusCode.ShouldBe(HttpStatusCode.Conflict, await released.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_tool_approval_an_erased_continuation_delivered_for_a_run_closed_before_it_started_is_not_run_again()
    {
        using var database = new TempSqliteDatabase("release-tool-closed-continued");
        var subject = new MutableSubject();
        var calls = new int[1];
        await using var host = await StartToolHostAsync(
            calls,
            services =>
            {
                services.AddSingleton<IDataSubjectResolver>(subject);
                services.Configure<TraconSchedulingOptions>(static options => options.RunWorker = false);
            },
            builder =>
            {
                builder.UseSqlite(database.ConnectionString);
                builder.UseWorkflows(static options =>
                {
                    options.ResumeInterruptedRuns = true;
                    options.MaxResumeAttempts = 1;
                });
                LoseDeliveryRecords(builder);
            });
        var waiting = await ToolApprovalWorkflowHost.RunToApprovalAsync(host, ToolApprovalWorkflowHost.CodeApproval);
        var head = await QueueApprovalAsync(host, waiting);
        await CloseFromOutsideAsync(host, head, RunStatus.Canceled);
        await QueuedWorkflowHarness.FinishWithWorkerAsync(host, head);
        var continuation = (await AppliedRunsAsync(host)).ShouldHaveSingleItem();
        (await host.WaitForTerminalRunAsync(continuation)).Status.ShouldBe(RunStatus.Completed);
        calls[0].ShouldBe(1);
        await EraseRunsAsync(host, subject, continuation);

        var again = await QueueApprovalAsync(host, waiting);
        await RunQueuedWorkAsync(host, again);

        calls[0].ShouldBe(1);
        again.ShouldBe(head);

        using var released = await AbandonAsync(host, waiting.Run.Id, head);

        released.StatusCode.ShouldBe(HttpStatusCode.Conflict, await released.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_tool_approval_left_without_its_job_is_not_started()
    {
        // No job row, so nothing shows whether a worker ever had one: a job that ran is removed by retention too.
        var calls = new int[1];
        await using var host = await StartToolHostAsync(
            calls,
            static services => services.Configure<TraconSchedulingOptions>(static options => options.RunWorker = false),
            static builder =>
            {
                builder.Services.ThrowFrom<IJobStore>(
                    nameof(IJobStore.EnqueueAsync),
                    static () => new StoppedProcessException(),
                    times: 1,
                    when: static arguments => arguments[0] is JobRecord { HandlerKey: JobHandlerKeys.WorkflowRun });
                // A stopped process writes nothing more, so it cannot give the answer up either.
                builder.Services.ThrowFrom<IWorkflowResponseStore>(
                    nameof(IWorkflowResponseStore.AbandonAsync),
                    static () => new StoppedProcessException(),
                    times: 1);
                builder.Services.ThrowFrom<IRunStore>(
                    nameof(IRunStore.CompleteRunAsync),
                    static () => new StoppedProcessException(),
                    times: 1,
                    when: static arguments => arguments[0] is RunCompletion { Error: { } error }
                        && string.Equals(error.Type, typeof(StoppedProcessException).FullName, StringComparison.Ordinal));
            });
        var waiting = await ToolApprovalWorkflowHost.RunToApprovalAsync(host, ToolApprovalWorkflowHost.CodeApproval);

        // The process stops between the answer's record and its job.
        await Should.ThrowAsync<StoppedProcessException>(async () => await QueuedWorkflowHarness.PostAsync(
            host, $"/api/workflows/runs/{waiting.Run.Id}/respond", new { requestId = waiting.RequestId, approved = true }));
        var head = (await RecordsAsync(host, waiting.Run.Id)).ShouldHaveSingleItem().ResponseRunId;
        (await StatusOfAsync(host, head)).ShouldBe(RunStatus.Queued);
        (await QueuedWorkflowHarness.JobsAsync(host)).ShouldBeEmpty();

        using var again = await QueuedWorkflowHarness.PostAsync(
            host, $"/api/workflows/runs/{waiting.Run.Id}/respond", new { requestId = waiting.RequestId, approved = true });

        again.StatusCode.ShouldBe(HttpStatusCode.Conflict, await again.Content.ReadAsStringAsync());
        (await QueuedWorkflowHarness.JobsAsync(host)).ShouldBeEmpty("a missing job is not written for a tool call");
        calls[0].ShouldBe(0);
    }

    [Fact]
    public async Task A_queued_tool_approval_a_worker_runs_while_the_repeat_is_judged_is_not_run_again()
    {
        // The worker takes the job and runs it to its failure between the gate's first read of the job and its next read
        // of the run.
        var calls = new int[1];
        var head = Guid.Empty;
        var jobWasRead = false;
        var raced = false;
        TraconTestHost? started = null;
        await using var host = await StartToolHostAsync(
            calls,
            static services => services.Configure<TraconSchedulingOptions>(static options => options.RunWorker = false),
            builder =>
            {
                builder.Services.RunBefore<IJobStore>(
                    nameof(IJobStore.GetAsync),
                    () =>
                    {
                        jobWasRead = true;

                        return Task.CompletedTask;
                    },
                    times: int.MaxValue,
                    when: arguments => arguments[1] is Guid job && job == head);
                builder.Services.RunBefore<IRunStore>(
                    nameof(IRunStore.GetRunAsync),
                    async () =>
                    {
                        raced = true;
                        await QueuedWorkflowHarness.FinishWithWorkerAsync(started!, head);
                    },
                    when: arguments => jobWasRead && arguments[0] is Guid run && run == head);
            });
        started = host;
        var waiting = await ToolApprovalWorkflowHost.RunToApprovalAsync(host, FailingApproval);
        head = await QueueApprovalAsync(host, waiting);

        var again = await QueueApprovalAsync(host, waiting);
        await RunQueuedWorkAsync(host, again);

        raced.ShouldBeTrue("the premise: the worker ran the job while the repeat was judged");
        calls[0].ShouldBe(1);
        again.ShouldBe(head);
    }

    [Fact]
    public async Task A_tool_approval_whose_job_still_waits_is_not_released()
    {
        var calls = new int[1];
        await using var host = await StartToolHostAsync(
            calls,
            static services => services.Configure<TraconSchedulingOptions>(static options => options.RunWorker = false));
        var waiting = await ToolApprovalWorkflowHost.RunToApprovalAsync(host, ToolApprovalWorkflowHost.CodeApproval);
        var head = await QueueApprovalAsync(host, waiting);

        using var refused = await AbandonAsync(host, waiting.Run.Id, head);

        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict, await refused.Content.ReadAsStringAsync());
        calls[0].ShouldBe(0);
    }

    [Fact]
    public async Task A_tool_approval_whose_job_could_not_be_written_can_be_given_again()
    {
        var calls = new int[1];
        await using var host = await StartToolHostAsync(
            calls,
            static services => services.Configure<TraconSchedulingOptions>(static options => options.RunWorker = false),
            static builder => RefuseTheJobOnce(builder));
        var waiting = await ToolApprovalWorkflowHost.RunToApprovalAsync(host, ToolApprovalWorkflowHost.CodeApproval);

        await Should.ThrowAsync<JobStoreAwayException>(async () => await QueueApprovalAsync(host, waiting));
        var lost = (await RecordsAsync(host, waiting.Run.Id)).ShouldHaveSingleItem();
        lost.Status.ShouldBe(WorkflowResponseStatus.Abandoned, "no job was written, so no worker can have taken one");

        var again = await QueueApprovalAsync(host, waiting);
        await RunQueuedWorkAsync(host, again);

        again.ShouldNotBe(lost.ResponseRunId);
        calls[0].ShouldBe(1);
    }

    [Fact]
    public async Task A_tool_approval_whose_job_could_not_be_written_or_read_back_stays_closed()
    {
        var away = false;
        var calls = new int[1];
        await using var host = await StartToolHostAsync(
            calls,
            static services => services.Configure<TraconSchedulingOptions>(static options => options.RunWorker = false),
            builder =>
            {
                // The queue goes away with the write it refuses, so the job cannot be read back either.
                builder.Services.ThrowFrom<IJobStore>(
                    nameof(IJobStore.EnqueueAsync),
                    () =>
                    {
                        away = true;

                        return new JobStoreAwayException();
                    },
                    times: 1,
                    when: static arguments => arguments[0] is JobRecord { HandlerKey: JobHandlerKeys.WorkflowRun });
                builder.Services.ThrowFrom<IJobStore>(
                    nameof(IJobStore.GetAsync),
                    static () => new JobStoreAwayException(),
                    when: _ => away);
            });
        var waiting = await ToolApprovalWorkflowHost.RunToApprovalAsync(host, ToolApprovalWorkflowHost.CodeApproval);
        await Should.ThrowAsync<JobStoreAwayException>(async () => await QueueApprovalAsync(host, waiting));
        away.ShouldBeTrue("the premise: the write was refused");
        away = false;
        (await RecordsAsync(host, waiting.Run.Id)).ShouldHaveSingleItem().Status.ShouldBe(WorkflowResponseStatus.Accepted);

        using var again = await QueuedWorkflowHarness.PostAsync(
            host, $"/api/workflows/runs/{waiting.Run.Id}/respond", new { requestId = waiting.RequestId, approved = true });
        using var different = await QueuedWorkflowHarness.PostAsync(
            host, $"/api/workflows/runs/{waiting.Run.Id}/respond", new { requestId = waiting.RequestId, approved = false });

        again.StatusCode.ShouldBe(HttpStatusCode.Conflict, "nothing is queued, so the repeat must not read as accepted");
        different.StatusCode.ShouldBe(HttpStatusCode.Conflict, await different.Content.ReadAsStringAsync());
        calls[0].ShouldBe(0);
    }

    [Fact]
    public async Task A_queued_answer_whose_job_could_not_be_written_keeps_its_claim_and_starts_again()
    {
        // An answer that is no tool approval: as before, the same answer starts again and no other one is taken.
        var harness = new WorkflowResponseHarness();
        await using var host = await StartAsync(
            harness, database: null, subject: null, runWorker: false, configureTracon: static builder => RefuseTheJobOnce(builder));
        var (sourceId, requestId) = await RunToAwaitAsync(host, SingleFlow);

        await Should.ThrowAsync<JobStoreAwayException>(async () => await QueueAnswerAsync(host, sourceId, requestId, approved: true));
        var lost = (await RecordsAsync(host, sourceId)).ShouldHaveSingleItem();
        lost.Status.ShouldBe(WorkflowResponseStatus.Accepted);

        using var different = await QueuedWorkflowHarness.PostAsync(
            host, $"/api/workflows/runs/{sourceId}/respond", new { requestId, approved = false });
        different.StatusCode.ShouldBe(HttpStatusCode.Conflict, await different.Content.ReadAsStringAsync());
        (await QueueAnswerAsync(host, sourceId, requestId, approved: true)).ShouldNotBe(lost.ResponseRunId);
    }

    [Fact]
    public async Task A_delivered_answer_whose_continuation_was_erased_starts_again_when_it_is_no_tool_approval()
    {
        // A known limit, kept as it was: with the continuation gone and no checkpoint of the first run, nothing can be
        // resumed, so the same answer starts the work again although the workflow received it.
        using var database = new TempSqliteDatabase("release-continuation-only-erased");
        var subject = new MutableSubject();
        var harness = new WorkflowResponseHarness();
        await using var host = await StartAsync(harness, database, subject, runWorker: false, resumeInterruptedRuns: true);
        var (sourceId, requestId) = await RunToAwaitAsync(host, SingleFlow);
        var head = await QueueAnswerAsync(host, sourceId, requestId, approved: true);
        await CloseRunAsync(host, head, RunStatus.Canceled);
        await QueuedWorkflowHarness.FinishWithWorkerAsync(host, head);
        var continuation = (await AppliedRunsAsync(host)).ShouldHaveSingleItem();
        await EraseRunsAsync(host, subject, continuation);

        using var again = await RespondAsync(host, sourceId, new { requestId, approved = true });
        var restarted = RunIdOf(await FramesAsync(again));

        restarted.ShouldNotBe(head);
    }

    [Fact]
    public async Task A_continuations_own_delivery_record_that_fails_does_not_cost_the_answers_record()
    {
        var head = Guid.Empty;
        var harness = new WorkflowResponseHarness();
        await using var host = await StartAsync(
            harness,
            database: null,
            subject: null,
            runWorker: false,
            resumeInterruptedRuns: true,
            configureTracon: builder => builder.Services.ThrowFrom<IWorkflowResponseStore>(
                nameof(IWorkflowResponseStore.MarkDeliveredAsync),
                static () => new InvalidOperationException("the delivery record could not be written"),
                when: arguments => arguments[0] is Guid run && run != head));
        var (sourceId, requestId) = await RunToAwaitAsync(host, SingleFlow);
        head = await QueueAnswerAsync(host, sourceId, requestId, approved: true);
        await CloseRunAsync(host, head, RunStatus.Canceled);
        await QueuedWorkflowHarness.FinishWithWorkerAsync(host, head);

        (await host.WaitForTerminalRunAsync((await AppliedRunsAsync(host)).ShouldHaveSingleItem())).Status.ShouldBe(RunStatus.Completed);
        (await RecordsAsync(host, sourceId)).ShouldHaveSingleItem().Status.ShouldBe(WorkflowResponseStatus.Delivered);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_repeat_of_an_answer_given_in_time_is_followed_after_its_request_closed(bool queued)
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await StartAsync(harness, database: null, subject: null, runWorker: false);
        var (sourceId, first) = await RunToFirstOfTwoAsync(host);
        var head = queued
            ? await QueueAnswerAsync(host, sourceId, first, approved: true)
            : await AnswerStreamedAsync(host, sourceId, first);

        if (queued)
        {
            await QueuedWorkflowHarness.FinishWithWorkerAsync(host, head);
        }

        await CloseTheRequestAsync(host, first);
        var runsBefore = (await WorkflowRunsAsync(host)).Count;

        var repeated = queued
            ? await QueueAnswerAsync(host, sourceId, first, approved: true)
            : await AnswerStreamedAsync(host, sourceId, first);

        repeated.ShouldBe(head);
        (await WorkflowRunsAsync(host)).Count.ShouldBe(runsBefore);

        using var different = await RespondAsync(host, sourceId, new { requestId = first, approved = false });
        different.StatusCode.ShouldBe(HttpStatusCode.Conflict, await different.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_queued_answer_left_without_its_job_is_finished_after_its_request_closed()
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await StartAsync(
            harness,
            database: null,
            subject: null,
            runWorker: false,
            configureTracon: static builder =>
            {
                builder.Services.ThrowFrom<IJobStore>(
                    nameof(IJobStore.EnqueueAsync),
                    static () => new StoppedProcessException(),
                    times: 1,
                    when: static arguments => arguments[0] is JobRecord { HandlerKey: JobHandlerKeys.WorkflowRun });
                builder.Services.ThrowFrom<IRunStore>(
                    nameof(IRunStore.CompleteRunAsync),
                    static () => new StoppedProcessException(),
                    times: 1,
                    when: static arguments => arguments[0] is RunCompletion { Error: { } error }
                        && string.Equals(error.Type, typeof(StoppedProcessException).FullName, StringComparison.Ordinal));
            });
        var (sourceId, first) = await RunToFirstOfTwoAsync(host);

        await Should.ThrowAsync<StoppedProcessException>(async () => await QueuedWorkflowHarness.PostAsync(
            host, $"/api/workflows/runs/{sourceId}/respond", new { requestId = first, approved = true }));
        var head = (await RecordsAsync(host, sourceId)).ShouldHaveSingleItem().ResponseRunId;
        (await QueuedWorkflowHarness.JobsAsync(host)).ShouldBeEmpty();
        await CloseTheRequestAsync(host, first);

        (await QueueAnswerAsync(host, sourceId, first, approved: true)).ShouldBe(head);
        (await QueuedWorkflowHarness.JobsAsync(host)).ShouldHaveSingleItem().Id.ShouldBe(head);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_release_works_while_only_a_resumed_run_waits_and_that_run_takes_the_new_answer(bool throughTheResumedRun)
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await StartAsync(harness, database: null, subject: null);
        var (sourceId, requestId) = await RunToAwaitAsync(host, FailingFlow);

        using var first = await RespondAsync(host, sourceId, new { requestId, approved = true });
        var head = RunIdOf(await FramesAsync(first));
        (await host.WaitForTerminalRunAsync(head)).Status.ShouldBe(RunStatus.Failed);

        // A resume publishes the same request again in a new run, which takes over the checkpoint it was resumed from.
        // Then the run the answer was given to is cancelled.
        using var resume = await host.Client.PostAsync(new Uri($"/tracon/api/workflows/runs/{sourceId}/resume", UriKind.Relative), null);
        var resumed = RunIdOf(await FramesAsync(resume));
        (await RequestsAsync(host, resumed)).ShouldHaveSingleItem().ShouldBe(requestId);
        await CancelRunAsync(host, sourceId);

        using var released = await AbandonAsync(host, throughTheResumedRun ? resumed : sourceId, head);

        released.StatusCode.ShouldBe(HttpStatusCode.OK, await released.Content.ReadAsStringAsync());
        using var answered = await RespondAsync(host, resumed, new { requestId, approved = false });
        (await host.WaitForTerminalRunAsync(RunIdOf(await FramesAsync(answered)))).Status.ShouldBe(RunStatus.Completed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_release_works_while_another_run_that_can_take_the_answer_waits_on_the_request(bool throughTheOtherRun)
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await StartAsync(harness, database: null, subject: null, runWorker: false);
        var (sourceId, first) = await RunToFirstOfTwoAsync(host);
        var second = (await RequestsAsync(host, sourceId)).Single(id => !string.Equals(id, first, StringComparison.Ordinal));

        // Answering the second request leaves a run that waits on the first, with a checkpoint of its own.
        var other = await AnswerStreamedAsync(host, sourceId, second);
        (await RequestsAsync(host, other)).Contains(first, StringComparer.Ordinal).ShouldBeTrue("the answer run waits on the first request");
        var head = await QueueAnswerAsync(host, sourceId, first, approved: true);
        await CancelRunAsync(host, head);
        await CancelRunAsync(host, sourceId);

        using var released = await AbandonAsync(host, throughTheOtherRun ? other : sourceId, head);

        released.StatusCode.ShouldBe(HttpStatusCode.OK, await released.Content.ReadAsStringAsync());
        using var answered = await RespondAsync(host, other, new { requestId = first, approved = false });
        (await host.WaitForTerminalRunAsync(RunIdOf(await FramesAsync(answered)))).Status.ShouldNotBe(RunStatus.Failed);
    }

    [Fact]
    public async Task A_release_of_an_answer_to_an_expired_request_is_refused()
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await StartAsync(harness, database: null, subject: null, runWorker: false);
        var (sourceId, first) = await RunToFirstOfTwoAsync(host);
        var head = await QueueAnswerAsync(host, sourceId, first, approved: true);
        await CancelRunAsync(host, head);
        await CloseTheRequestAsync(host, first);

        using var refused = await AbandonAsync(host, sourceId, head);

        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict, await refused.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_expired_request_takes_no_answer_while_the_run_still_waits_for_another(bool queued)
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await StartAsync(harness, database: null, subject: null, runWorker: false);
        var (sourceId, first) = await RunToFirstOfTwoAsync(host);
        var requests = host.Services.GetRequiredService<IWorkflowRequestStore>();

        // One of the two requests runs out of time, as one round of the expiry closes it.
        var closed = (await requests.ExpireAsync(DateTimeOffset.UtcNow.AddDays(2), max: 1)).ShouldHaveSingleItem();
        var open = (await RequestsAsync(host, sourceId)).Single(id => !string.Equals(id, closed.RequestId, StringComparison.Ordinal));
        var runsBefore = (await WorkflowRunsAsync(host)).Count;

        using var refused = queued
            ? await QueuedWorkflowHarness.PostAsync(host, $"/api/workflows/runs/{sourceId}/respond", new { requestId = closed.RequestId, approved = true })
            : await RespondAsync(host, sourceId, new { requestId = closed.RequestId, approved = true });

        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync()).ShouldContain("This request expired.");
        (await WorkflowRunsAsync(host)).Count.ShouldBe(runsBefore, "a refused answer opens no run");
        (await RespondEntriesAsync(host)).ShouldBeEmpty();

        using var accepted = await RespondAsync(host, sourceId, new { requestId = open, approved = true });
        (await FramesAsync(accepted))[0].Event.ShouldBe("run");
    }

    [Fact]
    public async Task An_unreachable_request_inbox_does_not_block_an_answer()
    {
        var inbox = new FailingInbox();
        var harness = new WorkflowResponseHarness();
        await using var host = await StartAsync(
            harness,
            database: null,
            subject: null,
            configureServices: services => services.AddSingleton<IWorkflowRequestStore>(provider =>
                inbox.Bind(new InMemoryWorkflowRequestStore(provider.GetRequiredService<ITenantContext>()))));
        var (sourceId, requestId) = await RunToAwaitAsync(host, SingleFlow);
        inbox.FailListing = true;

        using var answered = await RespondAsync(host, sourceId, new { requestId, approved = true });

        (await FramesAsync(answered))[^1].Event.ShouldBe("done");
        host.Logs.Entries.ShouldContain(static line => line.Contains("could not be read for run", StringComparison.Ordinal));
    }

    private static Task<TraconTestHost> StartAsync(
        WorkflowResponseHarness harness,
        TempSqliteDatabase? database,
        MutableSubject? subject,
        bool runWorker = true,
        bool tenancy = false,
        bool resumeInterruptedRuns = false,
        Action<IServiceCollection>? configureServices = null,
        Action<ITraconBuilder>? configureTracon = null)
        => harness.StartAsync(
            runWorker,
            tenancy,
            resumeInterruptedRuns,
            configureTracon: builder =>
            {
                if (database is not null)
                {
                    builder.UseSqlite(database.ConnectionString);
                }

                builder.AddWorkflow(
                    FailingFlow,
                    static _ => WorkflowResponseHarness.Build(FailingFlow, static approved => approved
                        ? throw new InvalidOperationException("the step after the answer failed")
                        : new ValueTask<string>("rejected")),
                    static options => options.ResponseMode = WorkflowResponseMode.SingleAnswer);

                builder.AddWorkflow(
                    TwoQuestions,
                    static _ => TwoQuestionGraph.Build(),
                    static options =>
                    {
                        options.ResponseMode = WorkflowResponseMode.SingleAnswer;
                        options.RequestTimeout = TimeSpan.FromDays(1);
                    });

                configureTracon?.Invoke(builder);
            },
            configureServices: services =>
            {
                if (subject is not null)
                {
                    services.AddSingleton<IDataSubjectResolver>(subject);
                }

                configureServices?.Invoke(services);
            });

    private static Task<TraconTestHost> StartToolHostAsync(
        int[] calls,
        Action<IServiceCollection>? configureServices = null,
        Action<ITraconBuilder>? configureTracon = null)
        => ToolApprovalWorkflowHost.StartAsync(
            AgentStepHost.PricedProvider().CallsTool(ToolApprovalWorkflowHost.Tool, new { orderId = "ORD-7" }).EchoesLastToolResult(),
            calls,
            configureServices,
            builder =>
            {
                builder.AddWorkflow(FailingApproval, services => BuildApprovalThenFails(services, calls));
                configureTracon?.Invoke(builder);
            });

    private static Workflow BuildApprovalThenFails(IServiceProvider services, int[] calls)
    {
        var agent = new AIAgentBinding(
            services.GetWorkflowAgent(FailingApproval, AgentStepHost.Agent),
            new AIAgentHostOptions { ForwardIncomingMessages = false });
        // The agent's host also passes a turn on while the approval waits; the step fails only once the call has run.
        Func<List<ChatMessage>, string> throwing = _ => calls[0] > 0
            ? throw new InvalidOperationException("the step after the tool failed")
            : "waiting for the call";
        var fail = throwing.BindAsExecutor("fail");

        return new WorkflowBuilder(agent).AddEdge(agent, fail).WithOutputFrom(fail).WithName(FailingApproval).Build();
    }

    /// <summary>Approves the tool call and returns the run, which failed after the call ran.</summary>
    private static async Task<Guid> ApproveAndFailAsync(TraconTestHost host, ToolApprovalWorkflowHost.WaitingRun waiting)
    {
        using var approve = await ToolApprovalWorkflowHost.RespondAsync(host, waiting, new { approved = true });
        var head = await ToolApprovalWorkflowHost.ReadRunIdAsync(approve);

        (await host.WaitForTerminalRunAsync(head)).Status.ShouldBe(RunStatus.Failed);

        return head;
    }

    /// <summary>Makes every delivery record fail to be written, the way a database that is away at that moment does.</summary>
    private static void LoseDeliveryRecords(ITraconBuilder builder)
        => builder.Services.ThrowFrom<IWorkflowResponseStore>(
            nameof(IWorkflowResponseStore.MarkDeliveredAsync),
            static () => new InvalidOperationException("the delivery record could not be written"));

    /// <summary>Refuses the named writes of the run store while <paramref name="away"/> says so.</summary>
    private static Action<ITraconBuilder> RefuseWrites(Func<bool> away, params string[] members)
        => builder =>
        {
            foreach (var member in members)
            {
                builder.Services.ThrowFrom<IRunStore>(
                    member,
                    static () => new InvalidOperationException("the run store is away"),
                    when: _ => away());
            }

            builder.Services.ThrowFrom<IWorkflowResponseStore>(
                nameof(IWorkflowResponseStore.MarkDeliveredAsync),
                static () => new InvalidOperationException("the store is away"),
                when: _ => away());
        };

    /// <summary>Lets a worker run what an answer queued, when it queued something that has not run.</summary>
    private static async Task RunQueuedWorkAsync(TraconTestHost host, Guid runId)
    {
        var jobs = host.Services.GetRequiredService<IJobStore>();

        if (await jobs.GetAsync(ToolApprovalWorkflowHost.TenantId(host), runId) is { Status: JobStatus.Pending })
        {
            await QueuedWorkflowHarness.FinishWithWorkerAsync(host, runId);
        }
    }

    /// <summary>Makes the queue refuse the first job of a workflow run, without writing it.</summary>
    private static void RefuseTheJobOnce(ITraconBuilder builder)
        => builder.Services.ThrowFrom<IJobStore>(
            nameof(IJobStore.EnqueueAsync),
            static () => new JobStoreAwayException(),
            times: 1,
            when: static arguments => arguments[0] is JobRecord { HandlerKey: JobHandlerKeys.WorkflowRun });

    private static async Task<RunStatus> StatusOfAsync(TraconTestHost host, Guid runId)
        => (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(runId)).ShouldNotBeNull().Status;

    /// <summary>Closes a run as a cancellation or a reconciliation does: its row, and its closing event.</summary>
    private static async Task CloseFromOutsideAsync(TraconTestHost host, Guid runId, RunStatus status)
    {
        var run = (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(runId)).ShouldNotBeNull();

        (await host.Services.GetRequiredService<RunClosure>().CloseAsync(new RunClosureRequest
        {
            RunId = runId,
            TenantId = run.TenantId,
            Status = status,
            Error = new RunError { Type = nameof(InvalidOperationException), Message = "closed from outside" },
        })).ShouldBeTrue();
    }

    /// <summary>Lets a test take away the checkpoints of chosen runs, as checkpoint retention does.</summary>
    private static void HideCheckpointsOf(ITraconBuilder builder, HashSet<Guid> runs)
    {
        var descriptor = builder.Services.Last(static candidate => candidate.ServiceType == typeof(IWorkflowCheckpointStore));

        builder.Services.AddSingleton<IWorkflowCheckpointStore>(provider =>
            new RetentionTakenCheckpoints(FaultInjection.Resolve<IWorkflowCheckpointStore>(provider, descriptor), runs));
    }

    /// <summary>Queues an answer to a tool approval and returns the run it opened.</summary>
    private static async Task<Guid> QueueApprovalAsync(TraconTestHost host, ToolApprovalWorkflowHost.WaitingRun waiting)
        => await QueueAnswerAsync(host, waiting.Run.Id, waiting.RequestId, approved: true);

    /// <summary>A queued single answer cancelled before it started: locked to the other answer, re-driven by the same one.</summary>
    private static async Task<(TraconTestHost Host, Guid SourceId, string RequestId, Guid Head)> LockedAnswerAsync(GatedResponseStore store)
    {
        var harness = new WorkflowResponseHarness();
        var host = await StartAsync(
            harness,
            database: null,
            subject: null,
            runWorker: false,
            configureServices: services => services.AddSingleton<IWorkflowResponseStore>(provider =>
                store.Bind(new InMemoryWorkflowResponseStore(provider.GetRequiredService<ITenantContext>()))));
        var (sourceId, requestId) = await RunToAwaitAsync(host, SingleFlow);
        var head = await QueueAnswerAsync(host, sourceId, requestId, approved: true);
        await CancelRunAsync(host, head);

        return (host, sourceId, requestId, head);
    }

    private static async Task<(Guid RunId, string RequestId)> RunToFirstOfTwoAsync(TraconTestHost host)
    {
        using var started = await host.Client.PostAsJsonAsync(
            $"/tracon/api/workflows/{TwoQuestions}/run", new WorkflowRunHttpRequest { Message = "the draft" });
        var runId = RunIdOf(await FramesAsync(started));
        var requests = await RequestsAsync(host, runId);
        requests.Count.ShouldBe(2);

        return (runId, requests[0]);
    }

    private static async Task<Guid> AnswerStreamedAsync(TraconTestHost host, Guid sourceId, string requestId)
    {
        using var answered = await RespondAsync(host, sourceId, new { requestId, approved = true });

        return RunIdOf(await FramesAsync(answered));
    }

    /// <summary>Closes one request of a two-request run, as one round of the expiry does.</summary>
    private static async Task CloseTheRequestAsync(TraconTestHost host, string requestId)
    {
        var requests = host.Services.GetRequiredService<IWorkflowRequestStore>();

        (await requests.ExpireAsync(DateTimeOffset.UtcNow.AddDays(2), max: 1)).ShouldHaveSingleItem().RequestId.ShouldBe(requestId);
    }

    private static async Task<Guid> QueueAnswerAsync(TraconTestHost host, Guid sourceId, string requestId, bool approved)
    {
        using var queued = await QueuedWorkflowHarness.PostAsync(
            host, $"/api/workflows/runs/{sourceId}/respond", new { requestId, approved });

        return await QueuedWorkflowHarness.AcceptedRunIdAsync(queued);
    }

    private static async Task CancelRunAsync(TraconTestHost host, Guid runId)
    {
        using var cancelled = await host.Client.PostAsync(new Uri($"/tracon/api/runs/{runId}/cancel", UriKind.Relative), null);

        cancelled.StatusCode.ShouldBe(HttpStatusCode.Accepted, await cancelled.Content.ReadAsStringAsync());
    }

    /// <summary>Closes a run's row as the given status, as a process that stopped, or a reconciliation, leaves it.</summary>
    private static async Task CloseRunAsync(TraconTestHost host, Guid runId, RunStatus status)
    {
        var runs = host.Services.GetRequiredService<IRunStore>();
        var run = (await runs.GetRunAsync(runId))!;

        await runs.CompleteRunAsync(new RunCompletion
        {
            RunId = runId,
            Status = status,
            CompletedAt = DateTimeOffset.UtcNow,
            EventCount = run.EventCount,
            TenantId = run.TenantId!,
        });

        (await runs.GetRunAsync(runId))!.Status.ShouldBe(status, "a row that was already closed is not written over");
    }

    /// <summary>Writes the row a recovery writes when it continues a run, without the delivery mark of its answer.</summary>
    private static async Task PlantContinuationAsync(TraconTestHost host, Guid sourceId, Guid head, RunStatus status)
    {
        var runs = host.Services.GetRequiredService<IRunStore>();
        var source = (await runs.GetRunAsync(sourceId))!;

        await runs.StartRunAsync(new RunStartInfo
        {
            RunId = Guid.NewGuid(),
            AgentName = source.WorkflowName!,
            Kind = RunKind.Workflow,
            WorkflowName = source.WorkflowName,
            Status = status,
            StartedAt = DateTimeOffset.UtcNow,
            TenantId = source.TenantId!,
            SessionId = source.SessionId,
            ContinuedFromRunId = head,
        });
    }

    private static async Task EraseRunsAsync(TraconTestHost host, MutableSubject subject, params Guid[] runIds)
    {
        subject.RunIds = runIds;

        using var erased = await host.Client.DeleteAsync(new Uri("/tracon/api/data-subjects/operator?dryRun=false", UriKind.Relative));

        erased.StatusCode.ShouldBe(HttpStatusCode.OK, await erased.Content.ReadAsStringAsync());

        foreach (var runId in runIds)
        {
            (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(runId)).ShouldBeNull();
        }
    }

    private static Task<HttpResponseMessage> AbandonAsync(
        TraconTestHost host,
        Guid sourceId,
        Guid responseRunId,
        string? reason = null,
        string? tenant = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/tracon/api/workflows/runs/{sourceId}/responses/{responseRunId}/abandon");

        if (reason is not null)
        {
            request.Content = JsonContent.Create(new { reason });
        }

        if (tenant is not null)
        {
            request.Headers.Add(TenantHeader, tenant);
        }

        return host.Client.SendAsync(request);
    }

    private static async Task<List<JsonElement>> InboxAsync(TraconTestHost host, string query)
    {
        using var listed = await host.Client.GetAsync(new Uri($"/tracon/api/workflows/requests?{query}", UriKind.Relative));

        return [.. (await TraconTestHost.ReadJsonAsync(listed)).EnumerateArray()];
    }

    private static async Task<IReadOnlyList<AuditEntry>> AbandonEntriesAsync(TraconTestHost host)
        => await host.Services.GetRequiredService<IAuditLog>().QueryAsync(new AuditQuery
        {
            Action = AbandonAction,
            TenantId = host.Services.GetRequiredService<ITenantContext>().TenantId,
        });

    /// <summary>The runs whose history says they gave the workflow an answer.</summary>
    private static async Task<List<Guid>> AppliedRunsAsync(TraconTestHost host)
    {
        var runs = host.Services.GetRequiredService<IRunStore>();
        var applied = new List<Guid>();

        foreach (var run in await WorkflowRunsAsync(host))
        {
            await foreach (var runEvent in runs.ReadEventsAsync(run.Id, 0))
            {
                if (runEvent.Type == RunEventType.WorkflowResponseApplied)
                {
                    applied.Add(run.Id);
                    break;
                }
            }
        }

        return applied;
    }

    private sealed class StoppedProcessException : Exception;

    private sealed class JobStoreAwayException : Exception;

    /// <summary>A checkpoint store whose listing of chosen runs is empty.</summary>
    private sealed class RetentionTakenCheckpoints(IWorkflowCheckpointStore inner, HashSet<Guid> taken) : IWorkflowCheckpointStore
    {
        public ValueTask<IReadOnlyList<WorkflowCheckpointRecord>> ListByRunAsync(string tenantId, Guid runId, CancellationToken cancellationToken = default)
            => taken.Contains(runId) ? new([]) : inner.ListByRunAsync(tenantId, runId, cancellationToken);

        public ValueTask<WorkflowCheckpointRecord> CreateAsync(WorkflowCheckpointRecord record, CancellationToken cancellationToken = default)
            => inner.CreateAsync(record, cancellationToken);

        public ValueTask<JsonElement?> ReadAsync(string tenantId, string sessionId, string checkpointId, CancellationToken cancellationToken = default)
            => inner.ReadAsync(tenantId, sessionId, checkpointId, cancellationToken);

        public ValueTask<IReadOnlyList<WorkflowCheckpointRecord>> ListAsync(string tenantId, string sessionId, CancellationToken cancellationToken = default)
            => inner.ListAsync(tenantId, sessionId, cancellationToken);

        public ValueTask<int> DeleteAsync(string tenantId, string sessionId, CancellationToken cancellationToken = default)
            => inner.DeleteAsync(tenantId, sessionId, cancellationToken);
    }

    /// <summary>Names the runs the next erasure removes.</summary>
    private sealed class MutableSubject : IDataSubjectResolver
    {
        public IReadOnlyList<Guid> RunIds { get; set; } = [];

        public ValueTask<DataSubjectScope> ResolveAsync(string subjectId, string tenantId, CancellationToken cancellationToken = default)
            => new(new DataSubjectScope { SessionIds = [], RunIds = RunIds, ConversationIds = [] });
    }

    /// <summary>A run gate that allows until told to deny.</summary>
    private sealed class SwitchableRunGate : IRunAuthorizationHandler
    {
        private volatile bool _deny;

        public bool Deny
        {
            get => _deny;
            set => _deny = value;
        }

        public RunAuthorizationRequest? LastAsked { get; private set; }

        public ValueTask<RunAuthorizationResult> AuthorizeRunAsync(RunAuthorizationRequest request, CancellationToken cancellationToken = default)
        {
            LastAsked = request;

            return new(_deny ? RunAuthorizationResult.Deny("not yours") : RunAuthorizationResult.Allow());
        }

        public ValueTask<RunAuthorizationResult> AuthorizeSessionAsync(SessionAuthorizationRequest request, CancellationToken cancellationToken = default)
            => new(RunAuthorizationResult.Allow());
    }

    /// <summary>An audit log that can refuse, or act after, a release's entry.</summary>
    private sealed class HookedAuditLog : IAuditLog
    {
        private readonly List<AuditEntry> _entries = [];

        public bool Fail { get; init; }

        public Action? AfterAbandonEntry { get; init; }

        public ValueTask WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default)
        {
            var abandon = string.Equals(entry.Action, AbandonAction, StringComparison.Ordinal);

            if (abandon && Fail)
            {
                throw new InvalidOperationException("audit store is unreachable");
            }

            lock (_entries)
            {
                _entries.Add(entry);
            }

            if (abandon)
            {
                AfterAbandonEntry?.Invoke();
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask<IReadOnlyList<AuditEntry>> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
        {
            lock (_entries)
            {
                return new([.. _entries.Where(entry => query.Action is null || string.Equals(entry.Action, query.Action, StringComparison.Ordinal))]);
            }
        }

        public ValueTask<AuditChainVerification> VerifyChainAsync(AuditChainQuery query, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("not exercised by this test");
    }

    /// <summary>An answer store that can stop one write until the test lets it go.</summary>
    private sealed class GatedResponseStore : IWorkflowResponseStore
    {
        private IWorkflowResponseStore _inner = null!;
        private int _arrived;
        private readonly TaskCompletionSource _barrier = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool StopReplace { get; set; }

        public bool StopAbandon { get; set; }

        /// <summary>The number of abandons that must arrive before any of them goes on; 0 for none.</summary>
        public int AbandonBarrier { get; init; }

        public TaskCompletionSource ReplaceReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource OpenReplace { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource AbandonReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource OpenAbandon { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public GatedResponseStore Bind(IWorkflowResponseStore inner)
        {
            _inner = inner;

            return this;
        }

        public async ValueTask<bool> ReplaceAsync(Guid abandonedResponseRunId, WorkflowResponseRecord replacement, CancellationToken cancellationToken = default)
        {
            if (StopReplace)
            {
                StopReplace = false;
                ReplaceReached.TrySetResult();
                await OpenReplace.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }

            return await _inner.ReplaceAsync(abandonedResponseRunId, replacement, cancellationToken);
        }

        public async ValueTask<bool> AbandonAsync(Guid responseRunId, CancellationToken cancellationToken = default)
        {
            if (StopAbandon)
            {
                AbandonReached.TrySetResult();
                await OpenAbandon.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }

            if (AbandonBarrier > 0)
            {
                if (Interlocked.Increment(ref _arrived) == AbandonBarrier)
                {
                    _barrier.TrySetResult();
                }

                await _barrier.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }

            return await _inner.AbandonAsync(responseRunId, cancellationToken);
        }

        public ValueTask<WorkflowResponseClaim> AddAsync(WorkflowResponseRecord record, CancellationToken cancellationToken = default)
            => _inner.AddAsync(record, cancellationToken);

        public ValueTask<WorkflowResponseRecord?> FindClaimAsync(string claimScope, string requestId, CancellationToken cancellationToken = default)
            => _inner.FindClaimAsync(claimScope, requestId, cancellationToken);

        public ValueTask MarkDeliveredAsync(Guid responseRunId, CancellationToken cancellationToken = default)
            => _inner.MarkDeliveredAsync(responseRunId, cancellationToken);

        public ValueTask<IReadOnlyList<WorkflowResponseRecord>> ListBySourceRunAsync(Guid sourceRunId, CancellationToken cancellationToken = default)
            => _inner.ListBySourceRunAsync(sourceRunId, cancellationToken);

        public ValueTask<WorkflowResponseRecord?> GetAsync(Guid responseRunId, CancellationToken cancellationToken = default)
            => _inner.GetAsync(responseRunId, cancellationToken);
    }

    /// <summary>A request inbox whose listing of one run can be made to fail.</summary>
    private sealed class FailingInbox : IWorkflowRequestStore
    {
        private IWorkflowRequestStore _inner = null!;

        public bool FailListing { get; set; }

        public FailingInbox Bind(IWorkflowRequestStore inner)
        {
            _inner = inner;

            return this;
        }

        public ValueTask<IReadOnlyList<WorkflowRequestRecord>> ListByRunAsync(Guid runId, CancellationToken cancellationToken = default)
            => FailListing ? throw new InvalidOperationException("the inbox is unreachable") : _inner.ListByRunAsync(runId, cancellationToken);

        public ValueTask AddAsync(IReadOnlyList<WorkflowRequestRecord> records, CancellationToken cancellationToken = default)
            => _inner.AddAsync(records, cancellationToken);

        public ValueTask<IReadOnlyList<WorkflowRequestRecord>> ListAsync(WorkflowRequestQuery query, CancellationToken cancellationToken = default)
            => _inner.ListAsync(query, cancellationToken);

        public ValueTask<int> MarkAnsweredAsync(string sessionId, string requestId, Guid responseRunId, DateTimeOffset answeredAt, CancellationToken cancellationToken = default)
            => _inner.MarkAnsweredAsync(sessionId, requestId, responseRunId, answeredAt, cancellationToken);

        public ValueTask<int> MarkUnansweredAsync(string sessionId, string requestId, Guid responseRunId, CancellationToken cancellationToken = default)
            => _inner.MarkUnansweredAsync(sessionId, requestId, responseRunId, cancellationToken);

        public ValueTask<int> CloseByRunAsync(Guid runId, DateTimeOffset closedAt, CancellationToken cancellationToken = default)
            => _inner.CloseByRunAsync(runId, closedAt, cancellationToken);

        public ValueTask<IReadOnlyList<WorkflowRequestRecord>> ExpireAsync(DateTimeOffset now, int max, CancellationToken cancellationToken = default)
            => _inner.ExpireAsync(now, max, cancellationToken);

        public ValueTask<IReadOnlyList<WorkflowRequestRecord>> ListStrandedAsync(int max, CancellationToken cancellationToken = default)
            => _inner.ListStrandedAsync(max, cancellationToken);
    }
}
