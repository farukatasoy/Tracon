using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.QueuedWorkflowHarness;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.WorkflowQueueKit;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.WorkflowResponseHarness;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// An answer queued from host code is judged by the one decision the streamed and the queued HTTP answers share: the
/// claim of a single-answer request, the audit entry before the run, the record that names the run.
/// </summary>
/// <remarks>
/// The waiting run is itself queued from host code and read from the stores, so no case sends an HTTP request.
/// </remarks>
public sealed partial class WorkflowRunQueueRespondTests
{
    [Fact]
    public async Task An_answer_queued_from_host_code_continues_the_run_in_the_worker_and_the_waiting_run_keeps_waiting()
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync();
        var (waiting, requestId) = await RunToAwaitAsync(host, BranchFlow);

        var answered = await AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = true });

        answered.RunId.ShouldNotBe(waiting.RunId);
        answered.JobId.ShouldBe(answered.RunId);
        answered.SessionId.ShouldBe(waiting.SessionId);

        var finished = await WaitForStatusAsync(host, answered.RunId, RunStatus.Completed);

        finished.SessionId.ShouldBe(waiting.SessionId);
        (await RunAsync(host, waiting.RunId)).ShouldNotBeNull().Status.ShouldBe(RunStatus.AwaitingInput, "an answer is a new run in the session");

        var job = (await JobAsync(host, answered.RunId)).ShouldNotBeNull();

        job.HandlerKey.ShouldBe(JobHandlerKeys.WorkflowRun);
        job.Payload.GetProperty("operation").GetString().ShouldBe("respond");
        job.Payload.GetProperty("sourceRunId").GetGuid().ShouldBe(waiting.RunId);
        job.Payload.GetProperty("requestId").GetString().ShouldBe(requestId);
        job.Payload.GetProperty("approved").GetBoolean().ShouldBeTrue();
    }

    /// <summary>
    /// The audit entry names the actor the host reports, and a host with no actor writes the system. The entry holds the
    /// answer's hash and never the answer.
    /// </summary>
    [Fact]
    public async Task An_answer_is_audited_as_the_system_when_the_host_has_no_actor_and_holds_a_hash_and_not_the_answer()
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync(runWorker: false);
        var (waiting, requestId) = await RunToAwaitAsync(host, BranchFlow, runWorker: false);

        await AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = true });

        var entry = (await RespondEntriesAsync(host)).ShouldHaveSingleItem();

        entry.Actor.ShouldBeNull("a background service has no user: the system acts");
        entry.Entity.ShouldBe($"workflow:{BranchFlow}");
        entry.After.ShouldNotBeNull().ShouldContain("answerHash", Case.Sensitive);
        entry.After.ShouldNotContain("approved", Case.Sensitive, "the entry carries a hash of the answer, never the answer");

        var record = (await RecordsAsync(host, waiting.RunId)).ShouldHaveSingleItem();

        record.RespondedBy.ShouldBeNull();
    }

    /// <summary>A single-answer workflow takes one answer per request: the same answer again follows the run the first started.</summary>
    [Fact]
    public async Task The_same_answer_again_to_a_single_answer_request_queues_nothing_and_names_the_first_run()
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync();
        var (waiting, requestId) = await RunToAwaitAsync(host, SingleFlow);

        var request = new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = true };
        var first = await AnswerAsync(host, request);

        await WaitForStatusAsync(host, first.RunId, RunStatus.Completed);

        var repeat = await AnswerAsync(host, request);

        repeat.RunId.ShouldBe(first.RunId);
        repeat.JobId.ShouldBe(first.JobId);
        (await RecordsAsync(host, waiting.RunId)).ShouldHaveSingleItem();
        (await RespondEntriesAsync(host)).ShouldHaveSingleItem("the repeat started nothing and wrote nothing");
        (await WorkflowRunsOfAsync(host)).Count.ShouldBe(2, "the waiting run and the one answer");
    }

    [Fact]
    public async Task A_different_answer_to_a_single_answer_request_is_a_conflict_that_names_neither_run_nor_answer()
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync();
        var (waiting, requestId) = await RunToAwaitAsync(host, SingleFlow);

        var first = await AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = true });
        await WaitForStatusAsync(host, first.RunId, RunStatus.Completed);

        var refused = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = false }));

        refused.Reason.ShouldBe(WorkflowQueueRefusal.Conflict);
        refused.Message.ShouldNotContain(first.RunId.ToString(), Case.Insensitive);
        (await RecordsAsync(host, waiting.RunId)).ShouldHaveSingleItem();
    }

    /// <summary>
    /// Two answers at the same moment: the claim decides, one starts the run and the other conflicts. A run the loser
    /// opened before it lost the claim is closed Canceled and named as the answer that was tried.
    /// </summary>
    /// <remarks>
    /// Both answers are held after they read "no claim yet", so both reach the write of the claim: the loser does not win by
    /// being late.
    /// </remarks>
    [Fact]
    public async Task Two_different_answers_at_once_start_one_run_and_refuse_the_other()
    {
        var harness = new WorkflowResponseHarness();
        var meeting = CallGate.MeetingOf(2);
        await using var host = await harness.StartAsync(runWorker: false, configureTracon: builder => AnswersMeetAtTheClaim(builder, meeting));
        var (waiting, requestId) = await RunToAwaitAsync(host, SingleFlow, runWorker: false);

        var answers = await Task.WhenAll(
            Attempt(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = true }),
            Attempt(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = false }));

        meeting.Arrived.ShouldBeGreaterThanOrEqualTo(2, "both answers read the request as unclaimed before either claimed it");
        answers.Count(static answer => answer.Queued is not null).ShouldBe(1, "one answer takes the request");
        answers.Count(static answer => answer.Refusal?.Reason == WorkflowQueueRefusal.Conflict).ShouldBe(1, "the other is refused");

        var winner = answers.Single(static answer => answer.Queued is not null).Queued!;

        var record = (await RecordsAsync(host, waiting.RunId)).ShouldHaveSingleItem();

        record.ResponseRunId.ShouldBe(winner.RunId);
        (await JobsOfAsync(host)).Count(static job => job.Payload.TryGetProperty("operation", out var operation) && string.Equals(operation.GetString(), "respond", StringComparison.Ordinal))
            .ShouldBe(1, "one job: the loser queued none");

        foreach (var run in (await WorkflowRunsOfAsync(host)).Where(run => run.Id != waiting.RunId && run.Id != winner.RunId))
        {
            run.Status.ShouldBe(RunStatus.Canceled, "a run opened by the answer that lost never starts");
            run.Error.ShouldNotBeNull().Type.ShouldBe(TraconErrorTypes.RequestAlreadyAnswered);
        }
    }

    [Fact]
    public async Task Two_identical_answers_at_once_start_one_run_and_both_name_it()
    {
        var harness = new WorkflowResponseHarness();
        var meeting = CallGate.MeetingOf(2);
        await using var host = await harness.StartAsync(runWorker: false, configureTracon: builder => AnswersMeetAtTheClaim(builder, meeting));
        var (waiting, requestId) = await RunToAwaitAsync(host, SingleFlow, runWorker: false);

        var request = new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = true };
        var answers = await Task.WhenAll(Attempt(host, request), Attempt(host, request));

        meeting.Arrived.ShouldBeGreaterThanOrEqualTo(2, "both answers read the request as unclaimed before either claimed it");
        answers.ShouldAllBe(static answer => answer.Queued != null, "an identical answer is never refused");
        answers.Select(static answer => answer.Queued!.RunId).Distinct().ShouldHaveSingleItem();
        (await RecordsAsync(host, waiting.RunId)).ShouldHaveSingleItem();

        // Both answers reach the claim together: the one that loses it has audited the run it opened, and that entry
        // stays and names the run as the answer that was tried. The run that started is audited once.
        var winner = answers[0].Queued!.RunId;
        var entries = await RespondEntriesAsync(host);

        entries.Count.ShouldBe(2, "each answer audited the run it opened before the claim decided");
        entries.Count(entry => entry.After!.Contains(winner.ToString(), StringComparison.OrdinalIgnoreCase)).ShouldBe(1);

        foreach (var run in (await WorkflowRunsOfAsync(host)).Where(run => run.Id != waiting.RunId && run.Id != winner))
        {
            run.Status.ShouldBe(RunStatus.Canceled);
        }
    }

    /// <summary>
    /// Two callers that give the same answer under one chosen run id share one run. The one that loses the claim must not close
    /// the row it shares with the winner: a worker that finds the row closed skips the job, and the answer is never applied.
    /// </summary>
    [Fact]
    public async Task Two_identical_answers_at_once_under_one_chosen_run_id_share_the_run_and_it_runs()
    {
        var harness = new WorkflowResponseHarness();
        var meeting = CallGate.MeetingOf(2);
        var closures = new ConcurrentQueue<RunCompletion>();
        await using var host = await harness.StartAsync(configureTracon: builder => AnswersMeetAtTheClaim(builder, meeting, closures));
        var (waiting, requestId) = await RunToAwaitAsync(host, SingleFlow);

        var chosen = Guid.NewGuid();
        var request = new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = true, NewRunId = chosen };
        var answers = await Task.WhenAll(Attempt(host, request), Attempt(host, request));

        meeting.Arrived.ShouldBeGreaterThanOrEqualTo(2, "both answers read the request as unclaimed before either claimed it");
        answers.ShouldAllBe(static answer => answer.Queued != null, "an identical answer is never refused");
        answers.Select(static answer => answer.Queued!.RunId).Distinct().ShouldHaveSingleItem().ShouldBe(chosen);

        var finished = await WaitForStatusAsync(host, chosen, RunStatus.Completed);

        finished.Error.ShouldBeNull("the loser did not close the winner's run");
        closures.Where(closure => closure.RunId == chosen).ShouldAllBe(static closure => closure.Status == RunStatus.Completed, "no answer closed the run the two share but its own worker");
        (await RecordsAsync(host, waiting.RunId)).ShouldHaveSingleItem();
        (await JobsOfAsync(host)).Count(static job => job.Payload.TryGetProperty("operation", out var operation) && string.Equals(operation.GetString(), "respond", StringComparison.Ordinal))
            .ShouldBe(1, "one job for the run the two answers share");
    }

    /// <summary>The loser of two different answers under one chosen run id is refused, and the winner's run is left alone.</summary>
    [Fact]
    public async Task Two_different_answers_at_once_under_one_chosen_run_id_refuse_one_and_leave_the_winners_run_alone()
    {
        var harness = new WorkflowResponseHarness();
        var meeting = CallGate.MeetingOf(2);
        var closures = new ConcurrentQueue<RunCompletion>();
        await using var host = await harness.StartAsync(configureTracon: builder => AnswersMeetAtTheClaim(builder, meeting, closures));
        var (waiting, requestId) = await RunToAwaitAsync(host, SingleFlow);

        var chosen = Guid.NewGuid();
        var answers = await Task.WhenAll(
            Attempt(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = true, NewRunId = chosen }),
            Attempt(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = false, NewRunId = chosen }));

        meeting.Arrived.ShouldBeGreaterThanOrEqualTo(2);
        answers.Count(static answer => answer.Queued is not null).ShouldBe(1, "one answer takes the request");
        answers.Count(static answer => answer.Refusal?.Reason == WorkflowQueueRefusal.Conflict).ShouldBe(1, "the other is refused");

        var finished = await WaitForStatusAsync(host, chosen, RunStatus.Completed);

        finished.Error.ShouldBeNull("the refused answer did not close the run the winner started");
        closures.Where(closure => closure.RunId == chosen).ShouldAllBe(static closure => closure.Status == RunStatus.Completed, "the refused answer closed nothing");
        (await RecordsAsync(host, waiting.RunId)).ShouldHaveSingleItem().ResponseRunId.ShouldBe(chosen);
    }

    [Fact]
    public async Task Two_identical_answers_at_once_under_one_chosen_run_id_to_a_branching_request_share_the_run()
    {
        var harness = new WorkflowResponseHarness();
        var meeting = CallGate.MeetingOf(2);
        var closures = new ConcurrentQueue<RunCompletion>();
        await using var host = await harness.StartAsync(configureTracon: builder => AnswersMeetAtTheClaim(builder, meeting, closures));
        var (waiting, requestId) = await RunToAwaitAsync(host, BranchFlow);

        var chosen = Guid.NewGuid();
        var request = new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = true, NewRunId = chosen };
        var answers = await Task.WhenAll(Attempt(host, request), Attempt(host, request));

        meeting.Arrived.ShouldBeGreaterThanOrEqualTo(2, "both answers were past the claim read before either wrote its record");
        answers.ShouldAllBe(static answer => answer.Queued != null, "an identical answer is never refused");
        answers.Select(static answer => answer.Queued!.RunId).Distinct().ShouldHaveSingleItem().ShouldBe(chosen);

        var finished = await WaitForStatusAsync(host, chosen, RunStatus.Completed);

        finished.Error.ShouldBeNull("the answer that met the other's record did not close the run they share");
        closures.Where(closure => closure.RunId == chosen).ShouldAllBe(static closure => closure.Status == RunStatus.Completed);
        (await RecordsAsync(host, waiting.RunId)).ShouldHaveSingleItem();
        (await JobsOfAsync(host)).Count(static job => job.Payload.TryGetProperty("operation", out var operation) && string.Equals(operation.GetString(), "respond", StringComparison.Ordinal))
            .ShouldBe(1, "one job for the run the two answers share");
    }

    [Fact]
    public async Task Two_different_answers_at_once_under_one_chosen_run_id_to_a_branching_request_refuse_one_and_leave_the_winners_run_alone()
    {
        var harness = new WorkflowResponseHarness();
        var meeting = CallGate.MeetingOf(2);
        var closures = new ConcurrentQueue<RunCompletion>();
        await using var host = await harness.StartAsync(configureTracon: builder => AnswersMeetAtTheClaim(builder, meeting, closures));
        var (waiting, requestId) = await RunToAwaitAsync(host, BranchFlow);

        var chosen = Guid.NewGuid();
        var answers = await Task.WhenAll(
            Attempt(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = true, NewRunId = chosen }),
            Attempt(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = false, NewRunId = chosen }));

        answers.Count(static answer => answer.Queued is not null).ShouldBe(1, "one answer owns the id");
        answers.Single(static answer => answer.Refusal is not null).Refusal!.Title.ShouldBe("Run identifier in use");

        var finished = await WaitForStatusAsync(host, chosen, RunStatus.Completed);

        finished.Error.ShouldBeNull("the refused answer did not close the run the winner started");
        closures.Where(closure => closure.RunId == chosen).ShouldAllBe(static closure => closure.Status == RunStatus.Completed, "the refused answer closed nothing");
        (await RecordsAsync(host, waiting.RunId)).ShouldHaveSingleItem().ResponseRunId.ShouldBe(chosen);
    }

    [Fact]
    public async Task Answers_to_two_waiting_runs_at_once_under_one_chosen_run_id_refuse_one_and_close_nothing()
    {
        var harness = new WorkflowResponseHarness();
        var meeting = CallGate.MeetingOf(2);
        var closures = new ConcurrentQueue<RunCompletion>();
        await using var host = await harness.StartAsync(configureTracon: builder => AnswersMeetAtTheClaim(builder, meeting, closures));
        var (first, firstRequest) = await RunToAwaitAsync(host, BranchFlow);
        var (second, secondRequest) = await RunToAwaitAsync(host, BranchFlow);

        var shared = Guid.NewGuid();
        var answers = await Task.WhenAll(
            Attempt(host, new WorkflowEnqueueRespondRequest { RunId = first.RunId, RequestId = firstRequest, Approved = true, NewRunId = shared }),
            Attempt(host, new WorkflowEnqueueRespondRequest { RunId = second.RunId, RequestId = secondRequest, Approved = true, NewRunId = shared }));

        meeting.Arrived.ShouldBeGreaterThanOrEqualTo(2);
        answers.Count(static answer => answer.Queued is not null).ShouldBe(1, "one answer owns the id");
        answers.Single(static answer => answer.Refusal is not null).Refusal!.Reason.ShouldBe(WorkflowQueueRefusal.Conflict);

        var finished = await WaitForStatusAsync(host, shared, RunStatus.Completed);

        finished.Error.ShouldBeNull("the answer to the other run did not close the winner's run");
        closures.Where(closure => closure.RunId == shared).ShouldAllBe(static closure => closure.Status == RunStatus.Completed, "the refused answer closed nothing");
        ((await RecordsAsync(host, first.RunId)).Count + (await RecordsAsync(host, second.RunId)).Count).ShouldBe(1);
    }

    [Fact]
    public async Task Answers_to_two_single_answer_runs_at_once_under_one_chosen_run_id_refuse_one_and_close_nothing()
    {
        var harness = new WorkflowResponseHarness();
        var meeting = CallGate.MeetingOf(2);
        var closures = new ConcurrentQueue<RunCompletion>();
        await using var host = await harness.StartAsync(configureTracon: builder => AnswersMeetAtTheClaim(builder, meeting, closures));
        var (first, firstRequest) = await RunToAwaitAsync(host, SingleFlow);
        var (second, secondRequest) = await RunToAwaitAsync(host, SingleFlow);

        var shared = Guid.NewGuid();
        var answers = await Task.WhenAll(
            Attempt(host, new WorkflowEnqueueRespondRequest { RunId = first.RunId, RequestId = firstRequest, Approved = true, NewRunId = shared }),
            Attempt(host, new WorkflowEnqueueRespondRequest { RunId = second.RunId, RequestId = secondRequest, Approved = true, NewRunId = shared }));

        answers.Count(static answer => answer.Queued is not null).ShouldBe(1, "one answer owns the id");
        answers.Single(static answer => answer.Refusal is not null).Refusal!.Title.ShouldBe("Run identifier in use");

        var finished = await WaitForStatusAsync(host, shared, RunStatus.Completed);

        finished.Error.ShouldBeNull("the answer to the other run did not close the winner's run");
        closures.Where(closure => closure.RunId == shared).ShouldAllBe(static closure => closure.Status == RunStatus.Completed);
    }

    /// <summary>
    /// A chosen run id that a run of another tenant holds is refused as a conflict that does not name that tenant, and the
    /// other tenant's run is left as it was. Nothing is written for the refused tenant but the audit entry, which is written
    /// before any row (a refused audit entry leaves no run) and names the run as the answer that was tried.
    /// </summary>
    [Fact]
    public async Task An_answer_under_a_run_id_another_tenant_holds_is_a_conflict_and_leaves_that_run_alone()
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync(runWorker: false);
        var (acme, acmeRequest) = await RunToAwaitAsync(host, BranchFlow, tenant: "acme", runWorker: false);
        var (globex, globexRequest) = await RunToAwaitAsync(host, BranchFlow, tenant: "globex", runWorker: false);

        var shared = Guid.NewGuid();

        await AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = acme.RunId, RequestId = acmeRequest, Approved = true, NewRunId = shared }, tenant: "acme");

        var refused = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = globex.RunId, RequestId = globexRequest, Approved = true, NewRunId = shared }, tenant: "globex"));

        refused.Reason.ShouldBe(WorkflowQueueRefusal.Conflict);
        refused.Message.ShouldNotContain("acme", Case.Insensitive);

        var kept = (await RunAsync(host, shared, "acme")).ShouldNotBeNull();

        kept.Status.ShouldBe(RunStatus.Queued, "the other tenant's row is as the first answer opened it");
        (await JobAsync(host, shared, "acme")).ShouldNotBeNull();
        (await RunAsync(host, shared, "globex")).ShouldBeNull();
        (await JobAsync(host, shared, "globex")).ShouldBeNull("the refused answer queued no job");

        using var ambient = AmbientTenantScope.Begin("globex");

        (await host.Services.GetRequiredService<IWorkflowResponseStore>().ListBySourceRunAsync(globex.RunId)).ShouldBeEmpty("no record names a run that never started");
    }

    [Fact]
    public async Task Every_answer_to_a_branching_request_opens_its_own_run()
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync();
        var (waiting, requestId) = await RunToAwaitAsync(host, BranchFlow);

        var first = await AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = true });
        var second = await AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = false });

        second.RunId.ShouldNotBe(first.RunId);
        (await RecordsAsync(host, waiting.RunId)).Count.ShouldBe(2);

        await WaitForStatusAsync(host, first.RunId, RunStatus.Completed);
        await WaitForStatusAsync(host, second.RunId, RunStatus.Completed);
    }

    /// <summary>Failure mode: every refusal comes before the first write.</summary>
    [Fact]
    public async Task An_answer_that_cannot_be_applied_is_refused_and_writes_nothing()
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync(runWorker: false);
        var (waiting, requestId) = await RunToAwaitAsync(host, SingleFlow, runWorker: false);

        var runsBefore = (await WorkflowRunsOfAsync(host)).Count;
        var jobsBefore = (await JobsOfAsync(host)).Count;

        // The port takes a yes/no; a text answer cannot be read into it.
        var wrongShape = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Text = "yes" }));

        wrongShape.Reason.ShouldBe(WorkflowQueueRefusal.Invalid);
        wrongShape.Message.ShouldContain(Port, Case.Sensitive);

        var notPending = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = "no-such-request", Approved = true }));

        notPending.Reason.ShouldBe(WorkflowQueueRefusal.Invalid);
        notPending.Message.ShouldContain("no-such-request", Case.Sensitive);

        var unknownRun = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = Guid.NewGuid(), RequestId = requestId, Approved = true }));

        unknownRun.Reason.ShouldBe(WorkflowQueueRefusal.NotFound);

        var badVersion = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = true, DefinitionVersion = 0 }));

        badVersion.Reason.ShouldBe(WorkflowQueueRefusal.Invalid);

        (await WorkflowRunsOfAsync(host)).Count.ShouldBe(runsBefore);
        (await JobsOfAsync(host)).Count.ShouldBe(jobsBefore);
        (await RecordsAsync(host, waiting.RunId)).ShouldBeEmpty();
        (await RespondEntriesAsync(host)).ShouldBeEmpty("a refused answer is not audited as one that started a run");
    }

    [Fact]
    public async Task An_answer_to_a_run_that_is_not_waiting_is_refused()
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync();
        var (waiting, requestId) = await RunToAwaitAsync(host, BranchFlow);
        var answered = await AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = true });

        await WaitForStatusAsync(host, answered.RunId, RunStatus.Completed);

        // The answer's own run has ended; it waits for nothing.
        var refused = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = answered.RunId, RequestId = requestId, Approved = true }));

        refused.Reason.ShouldBe(WorkflowQueueRefusal.Invalid);
        refused.Message.ShouldContain("not awaiting human input", Case.Sensitive);
    }

    [Fact]
    public async Task A_run_of_another_tenant_cannot_be_answered()
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync(runWorker: false);
        var (waiting, requestId) = await RunToAwaitAsync(host, BranchFlow, tenant: "acme", runWorker: false);

        var refused = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = true }, tenant: "globex"));

        refused.Reason.ShouldBe(WorkflowQueueRefusal.NotFound);
        (await JobsOfAsync(host, "acme")).ShouldHaveSingleItem("only the waiting run's own job");
        (await RecordsAsync(host, waiting.RunId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task With_queuing_turned_off_an_answer_is_refused_before_anything_is_decided()
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync(runWorker: false);
        var (waiting, requestId) = await RunToAwaitAsync(host, BranchFlow, runWorker: false);

        // The run is already waiting; queuing is turned off from here on. The monitor hands out one instance, so the
        // switch is seen by every scope.
        host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<TraconAsyncRunOptions>>()
            .CurrentValue.Enabled = false;

        var refused = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = true }));

        refused.Reason.ShouldBe(WorkflowQueueRefusal.NotSupported);
        (await RecordsAsync(host, waiting.RunId)).ShouldBeEmpty("deciding writes the audit entry, the run and the record; a refusal after them would leave all three");
        (await RespondEntriesAsync(host)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_second_answer_under_the_same_new_run_id_queues_nothing()
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync();
        var (waiting, requestId) = await RunToAwaitAsync(host, BranchFlow);

        var request = new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = true, NewRunId = Guid.NewGuid() };
        var first = await AnswerAsync(host, request);

        await WaitForStatusAsync(host, first.RunId, RunStatus.Completed);
        await WaitForJobAsync(host, first.RunId);

        var repeat = await AnswerAsync(host, request);

        repeat.ShouldBe(first);
        (await RecordsAsync(host, waiting.RunId)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task An_answer_takes_the_labels_of_the_waiting_run_when_the_caller_has_none()
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync();
        var (waiting, requestId) = await RunToAwaitAsync(
            host,
            BranchFlow,
            labels: new Dictionary<string, string>(StringComparer.Ordinal) { ["episode"] = "7" });

        var answered = await AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = true });
        var row = await WaitForStatusAsync(host, answered.RunId, RunStatus.Completed);

        row.Labels.ShouldNotBeNull().ShouldContainKeyAndValue("episode", "7");
    }

    [Fact]
    public async Task A_text_answer_is_carried_to_the_worker_as_written()
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync(runWorker: false);
        var (waiting, requestId) = await RunToAwaitAsync(host, NoteFlow, runWorker: false);

        var answered = await AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Text = "a note, as typed" });

        (await JobAsync(host, answered.RunId)).ShouldNotBeNull().Payload.GetProperty("text").GetString().ShouldBe("a note, as typed");
    }

    /// <summary>A structured answer is read as the type the port expects, and its JSON travels in the job as the caller wrote it.</summary>
    [Fact]
    public async Task A_json_answer_is_read_as_the_ports_type_and_carried_to_the_worker()
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync(
            configureTracon: static builder => builder.AddWorkflow("decision-flow", static _ => BuildDecisionWorkflow(), "Waits for a structured decision."));
        var (waiting, requestId) = await RunToAwaitAsync(host, "decision-flow");

        using var wrong = JsonDocument.Parse("""{"approved":"maybe"}""");

        var refused = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Data = wrong.RootElement.Clone() }));

        refused.Reason.ShouldBe(WorkflowQueueRefusal.Invalid);
        refused.Message.ShouldContain(nameof(WorkflowRespondValidationTests.ReviewDecision), Case.Sensitive);

        using var fits = JsonDocument.Parse("""{"approved":true,"note":"ship it"}""");

        var answered = await AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Data = fits.RootElement.Clone() });

        await WaitForStatusAsync(host, answered.RunId, RunStatus.Completed);

        var data = (await JobAsync(host, answered.RunId)).ShouldNotBeNull().Payload.GetProperty("data");

        data.GetProperty("approved").GetBoolean().ShouldBeTrue();
        data.GetProperty("note").GetString().ShouldBe("ship it");
    }

    /// <summary>Holds every read of a request's claim until <paramref name="meeting"/> is full, so both answers read "no claim" first.</summary>
    /// <param name="builder">The Tracon chain.</param>
    /// <param name="meeting">The gate the answers wait at.</param>
    /// <param name="closures">When given, every closure the run store writes is recorded here.</param>
    private static void AnswersMeetAtTheClaim(ITraconBuilder builder, CallGate.Meeting meeting, ConcurrentQueue<RunCompletion>? closures = null)
    {
        builder.Services.HoldAfter<IWorkflowResponseStore>(nameof(IWorkflowResponseStore.FindClaimAsync), _ => meeting.ArriveAsync());

        if (closures is not null)
        {
            builder.Services.HoldAfter<IRunStore>(
                nameof(IRunStore.CompleteRunAsync),
                arguments =>
                {
                    closures.Enqueue((RunCompletion)arguments[0]!);

                    return Task.CompletedTask;
                });
        }
    }

    private static Task<WorkflowQueuedRun> AnswerAsync(TraconTestHost host, WorkflowEnqueueRespondRequest request, string? tenant = null)
        => WithQueueAsync(host, async queue => await queue.EnqueueRespondAsync(request), tenant);

    private static async Task<(WorkflowQueuedRun? Queued, TraconWorkflowQueueException? Refusal)> Attempt(
        TraconTestHost host,
        WorkflowEnqueueRespondRequest request)
    {
        try
        {
            return (await Task.Run(() => AnswerAsync(host, request)), null);
        }
        catch (TraconWorkflowQueueException refusal)
        {
            return (null, refusal);
        }
    }

    /// <summary>Queues a run of a graph from host code and waits until it asks for its answer.</summary>
    private static async Task<(WorkflowQueuedRun Run, string RequestId)> RunToAwaitAsync(
        TraconTestHost host,
        string workflow,
        string? tenant = null,
        bool runWorker = true,
        IReadOnlyDictionary<string, string>? labels = null)
    {
        var queued = await EnqueueRunAsync(
            host,
            new WorkflowEnqueueRunRequest { WorkflowName = workflow, Message = "the draft", Labels = labels },
            tenant);

        if (!runWorker)
        {
            // No worker leases the job: play it the way a worker does, so the run waits for its answer.
            var job = await LeaseAsync(host, "worker", TimeSpan.FromMinutes(5));

            await RunAttemptAsync(host, job, "worker");
        }

        await WaitForStatusAsync(host, queued.RunId, RunStatus.AwaitingInput, tenant);

        using var ambient = tenant is null ? null : AmbientTenantScope.Begin(tenant);

        var pending = await host.Services.GetRequiredService<IWorkflowRunner>().ListPendingRequestsAsync(queued.RunId);

        return (queued, pending.ShouldHaveSingleItem().RequestId);
    }

    private static Workflow BuildDecisionWorkflow()
    {
        var port = RequestPort.Create<string, WorkflowRespondValidationTests.ReviewDecision>("decision-port").BindAsExecutor(allowWrappedRequests: false);

        var start = ExecutorBindingExtensions.BindAsExecutor<List<ChatMessage>, string>(
            static messages => $"Review: {messages.LastOrDefault()?.Text ?? string.Empty}",
            id: "start");

        var end = ExecutorBindingExtensions.BindAsExecutor<WorkflowRespondValidationTests.ReviewDecision, string>(
            static decision => decision.Approved ? $"approved: {decision.Note}" : "rejected",
            id: "end");

        return new WorkflowBuilder(start)
            .AddEdge(start, port)
            .AddEdge(port, end)
            .WithOutputFrom(end)
            .WithName("decision-flow")
            .Build();
    }
}
