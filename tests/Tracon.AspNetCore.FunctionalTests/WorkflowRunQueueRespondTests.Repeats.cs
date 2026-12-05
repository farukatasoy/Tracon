using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.WorkflowQueueKit;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.WorkflowResponseHarness;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// An answer under a chosen run id that a queued job already carries: the record of the answer that owns the id judges
/// it before any check of the waiting run, so the same answer gets its run and any other answer is a conflict.
/// </summary>
public sealed partial class WorkflowRunQueueRespondTests
{
    [Theory]
    [InlineData(BranchFlow, false, null)]
    [InlineData(SingleFlow, false, null)]
    [InlineData(BranchFlow, true, true)]
    public async Task A_different_answer_under_the_id_of_a_queued_answer_is_a_conflict(string flow, bool approved, bool? remember)
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync(runWorker: false);
        var (waiting, requestId) = await RunToAwaitAsync(host, flow, runWorker: false);
        var chosen = Guid.NewGuid();

        var first = await AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = true, NewRunId = chosen });
        var counts = await CountAsync(host, waiting.RunId);

        // A different decision, or the same decision with "remember" added: the record's digest tells them apart.
        var refused = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = approved, Remember = remember, NewRunId = chosen }));

        refused.Reason.ShouldBe(WorkflowQueueRefusal.Conflict);
        refused.Title.ShouldBe("Run identifier in use");
        (await CountAsync(host, waiting.RunId)).ShouldBe(counts, "a refused answer writes no record, no job, no run and no audit entry");
        (await JobAsync(host, chosen)).ShouldNotBeNull().Payload.GetProperty("approved").GetBoolean().ShouldBeTrue("the first answer's job stands");
        (await AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = true, NewRunId = chosen }))
            .ShouldBe(first, "the same answer still gets its run");
    }

    /// <summary>
    /// The waiting run was cancelled, or closed when its request expired, after the answer was queued. The same answer
    /// still gets the run it started, not the "not awaiting human input" refusal a new answer gets.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_repeat_of_a_queued_answer_returns_its_run_after_the_source_stopped_waiting(bool cancelled)
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync(runWorker: false);
        var (waiting, requestId) = await RunToAwaitAsync(host, SingleFlow, runWorker: false);
        var request = new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = true, NewRunId = Guid.NewGuid() };

        var first = await AnswerAsync(host, request);

        await StopWaitingAsync(host, waiting.RunId, cancelled);

        var counts = await CountAsync(host, waiting.RunId);

        (await AnswerAsync(host, request)).ShouldBe(first);
        (await CountAsync(host, waiting.RunId)).ShouldBe(counts, "a repeat writes nothing");
    }

    [Fact]
    public async Task A_different_answer_after_the_source_stopped_waiting_is_a_conflict()
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync(runWorker: false);
        var (waiting, requestId) = await RunToAwaitAsync(host, SingleFlow, runWorker: false);
        var chosen = Guid.NewGuid();

        await AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = true, NewRunId = chosen });
        await StopWaitingAsync(host, waiting.RunId, cancelled: true);

        var counts = await CountAsync(host, waiting.RunId);

        var refused = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = false, NewRunId = chosen }));

        refused.Reason.ShouldBe(WorkflowQueueRefusal.Conflict, "the id is owned by another answer; whether the run still waits is not the question");
        (await CountAsync(host, waiting.RunId)).ShouldBe(counts);
    }

    [Fact]
    public async Task A_queued_answer_without_its_record_is_refused_under_its_id()
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync(runWorker: false);
        var (waiting, requestId) = await RunToAwaitAsync(host, BranchFlow, runWorker: false);
        var chosen = Guid.NewGuid();

        // An answer's job that no record names: written by hand, as nothing in the product writes one.
        await EnqueueByHandAsync(
            host,
            chosen,
            BranchFlow,
            WorkflowRunJobPayload.Write(new WorkflowRunJobRequest
            {
                Operation = WorkflowRunJobPayload.RespondOperation,
                RunId = chosen,
                SessionId = waiting.SessionId,
                SourceRunId = waiting.RunId,
                RequestId = requestId,
                Approved = true,
            }));

        var counts = await CountAsync(host, waiting.RunId);

        var refused = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = true, NewRunId = chosen }));

        refused.Reason.ShouldBe(WorkflowQueueRefusal.Conflict);
        (await CountAsync(host, waiting.RunId)).ShouldBe(counts);
    }

    /// <summary>
    /// The record store fails once while the repeat reads it. The repeat fails with the store's own exception, not with a
    /// conflict a caller would take as "choose another id", and writes nothing; once the store answers, it gets its run.
    /// </summary>
    [Fact]
    public async Task A_repeat_whose_record_cannot_be_read_fails_writes_nothing_and_its_retry_returns_the_run()
    {
        var chosen = Guid.NewGuid();
        var armed = false;
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync(
            runWorker: false,
            configureTracon: builder => builder.Services.ThrowFrom<IWorkflowResponseStore>(
                nameof(IWorkflowResponseStore.GetAsync),
                static () => new RecordStoreDownException(),
                times: 1,
                when: arguments => Volatile.Read(ref armed) && arguments[0] is Guid runId && runId == chosen));
        var (waiting, requestId) = await RunToAwaitAsync(host, BranchFlow, runWorker: false);
        var request = new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = true, NewRunId = chosen };

        var first = await AnswerAsync(host, request);
        var counts = await CountAsync(host, waiting.RunId);
        var row = (await RunAsync(host, chosen)).ShouldNotBeNull();

        Volatile.Write(ref armed, true);

        await Should.ThrowAsync<RecordStoreDownException>(() => AnswerAsync(host, request));

        (await CountAsync(host, waiting.RunId)).ShouldBe(counts, "the failed repeat wrote no record, job, run or audit entry");
        ShouldBeUnchanged((await RunAsync(host, chosen)).ShouldNotBeNull(), row);

        (await AnswerAsync(host, request)).ShouldBe(first, "the store answers again: the same answer gets its run");
    }

    /// <summary>
    /// Once an answer's job is written the answer is taken: a store that fails a read after it does not fail the call, so
    /// the caller has no reason to send the answer again, under an id made for it or under the one it chose.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_store_that_fails_after_the_answers_job_is_written_does_not_fail_the_answer(bool chooseId)
    {
        var failing = false;
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync(
            runWorker: false,
            configureTracon: builder =>
            {
                builder.Services.HoldAfter<IJobStore>(
                    nameof(IJobStore.EnqueueAsync),
                    _ =>
                    {
                        Volatile.Write(ref failing, true);

                        return Task.CompletedTask;
                    },
                    when: static arguments => arguments[0] is JobRecord job &&
                                             job.Payload.TryGetProperty("operation", out var operation) &&
                                             string.Equals(operation.GetString(), "respond", StringComparison.Ordinal));
                builder.Services.ThrowFrom<IJobStore>(
                    nameof(IJobStore.GetAsync),
                    static () => new RecordStoreDownException(),
                    when: _ => Volatile.Read(ref failing));
            });
        var (waiting, requestId) = await RunToAwaitAsync(host, BranchFlow, runWorker: false);
        var chosen = chooseId ? Guid.NewGuid() : (Guid?)null;

        var answer = await AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = true, NewRunId = chosen });

        Volatile.Write(ref failing, false);

        if (chosen is { } id)
        {
            answer.RunId.ShouldBe(id);
        }

        (await JobAsync(host, answer.RunId)).ShouldNotBeNull("the answer's job was written before the store failed");
        (await RunAsync(host, answer.RunId)).ShouldNotBeNull().Status.ShouldBe(RunStatus.Queued);
    }

    /// <summary>A run's job under the chosen id is not an answer's: the answer is refused and the run's row is untouched.</summary>
    [Fact]
    public async Task An_answer_under_the_id_of_a_queued_run_is_refused_and_leaves_its_row()
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync(runWorker: false);
        var (waiting, requestId) = await RunToAwaitAsync(host, BranchFlow, runWorker: false);
        var chosen = Guid.NewGuid();

        WorkflowQueuedRun queuedRun;

        using (AmbientRunAttributionScope.Begin("ada", new Dictionary<string, string>(StringComparer.Ordinal) { ["episode"] = "9" }))
        {
            queuedRun = await EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = SingleFlow, Message = "another", RunId = chosen });
        }

        var row = (await RunAsync(host, chosen)).ShouldNotBeNull();
        var counts = await CountAsync(host, waiting.RunId);

        var refused = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = true, NewRunId = chosen }));

        refused.Reason.ShouldBe(WorkflowQueueRefusal.Conflict);
        (await CountAsync(host, waiting.RunId)).ShouldBe(counts);

        var after = (await RunAsync(host, chosen)).ShouldNotBeNull();

        ShouldBeUnchanged(after, row);
        after.WorkflowName.ShouldBe(SingleFlow);
        after.SessionId.ShouldBe(queuedRun.SessionId);
        after.UserId.ShouldBe("ada");
        (await JobAsync(host, chosen)).ShouldNotBeNull().Payload.GetProperty("operation").GetString().ShouldBe("run");
    }

    /// <summary>A resume's job under the chosen id is not an answer's, even when it resumes the run the answer is for.</summary>
    [Fact]
    public async Task An_answer_under_the_id_of_a_queued_resume_is_refused()
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync(runWorker: false);
        var (waiting, requestId) = await RunToAwaitAsync(host, BranchFlow, runWorker: false);
        var chosen = Guid.NewGuid();

        using var resume = JsonDocument.Parse($$"""{"runId":"{{chosen}}","operation":"resume","sourceRunId":"{{waiting.RunId}}"}""");

        await EnqueueByHandAsync(host, chosen, BranchFlow, resume.RootElement.Clone());

        var counts = await CountAsync(host, waiting.RunId);

        var refused = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = true, NewRunId = chosen }));

        refused.Reason.ShouldBe(WorkflowQueueRefusal.Conflict);
        (await CountAsync(host, waiting.RunId)).ShouldBe(counts);
        (await RunAsync(host, chosen)).ShouldBeNull("the refused answer opened no row");
        (await JobAsync(host, chosen)).ShouldNotBeNull().Payload.GetProperty("operation").GetString().ShouldBe("resume");
    }

    [Fact]
    public async Task An_answer_to_another_request_under_a_queued_answers_id_is_refused()
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync(runWorker: false);
        var (first, firstRequest) = await RunToAwaitAsync(host, BranchFlow, runWorker: false);
        var (second, secondRequest) = await RunToAwaitAsync(host, BranchFlow, runWorker: false);
        var chosen = Guid.NewGuid();

        await AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = first.RunId, RequestId = firstRequest, Approved = true, NewRunId = chosen });

        var counts = await CountAsync(host, second.RunId);

        var otherRun = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = second.RunId, RequestId = secondRequest, Approved = true, NewRunId = chosen }));

        otherRun.Reason.ShouldBe(WorkflowQueueRefusal.Conflict);

        var otherRequest = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = first.RunId, RequestId = "another-request", Approved = true, NewRunId = chosen }));

        otherRequest.Reason.ShouldBe(WorkflowQueueRefusal.Conflict, "a request id is checked against the job before the waiting run is");
        (await CountAsync(host, second.RunId)).ShouldBe(counts);
        (await JobAsync(host, chosen)).ShouldNotBeNull().Payload.GetProperty("sourceRunId").GetGuid().ShouldBe(first.RunId);
    }

    /// <summary>A workflow job under the chosen id whose payload cannot be read is nobody's to return: every operation is refused.</summary>
    [Fact]
    public async Task A_job_whose_payload_cannot_be_read_is_not_returned_under_its_id()
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync(runWorker: false);
        var (waiting, requestId) = await RunToAwaitAsync(host, BranchFlow, runWorker: false);
        var chosen = Guid.NewGuid();

        using var unreadable = JsonDocument.Parse($$"""{"runId":"{{chosen}}","operation":"dance"}""");

        await EnqueueByHandAsync(host, chosen, BranchFlow, unreadable.RootElement.Clone());

        var run = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => EnqueueRunAsync(host, new WorkflowEnqueueRunRequest { WorkflowName = BranchFlow, RunId = chosen }));
        var resume = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => WithQueueAsync(host, async queue => await queue.EnqueueResumeAsync(new WorkflowEnqueueResumeRequest { RunId = waiting.RunId, NewRunId = chosen })));
        var answer = await Should.ThrowAsync<TraconWorkflowQueueException>(
            () => AnswerAsync(host, new WorkflowEnqueueRespondRequest { RunId = waiting.RunId, RequestId = requestId, Approved = true, NewRunId = chosen }));

        run.Reason.ShouldBe(WorkflowQueueRefusal.Conflict);
        resume.Reason.ShouldBe(WorkflowQueueRefusal.Conflict);
        answer.Reason.ShouldBe(WorkflowQueueRefusal.Conflict);
        (await RecordsAsync(host, waiting.RunId)).ShouldBeEmpty();
    }

    /// <summary>The row is as it was: its state, workflow, session, attribution and link.</summary>
    private static void ShouldBeUnchanged(RunRecord after, RunRecord before)
    {
        after.Status.ShouldBe(before.Status);
        after.WorkflowName.ShouldBe(before.WorkflowName);
        after.SessionId.ShouldBe(before.SessionId);
        after.UserId.ShouldBe(before.UserId);
        (after.Labels ?? new Dictionary<string, string>(StringComparer.Ordinal)).ShouldBe(before.Labels ?? new Dictionary<string, string>(StringComparer.Ordinal), ignoreOrder: true);
        after.ContinuedFromRunId.ShouldBe(before.ContinuedFromRunId);
        after.StartedAt.ShouldBe(before.StartedAt);
    }

    /// <summary>Stops the waiting run: cancelled through the endpoint, or closed as an expired request closes it.</summary>
    private static async Task StopWaitingAsync(TraconTestHost host, Guid runId, bool cancelled)
    {
        if (cancelled)
        {
            using var response = await host.Client.PostAsync(new Uri($"/tracon/api/runs/{runId}/cancel", UriKind.Relative), content: null);

            response.IsSuccessStatusCode.ShouldBeTrue(await response.Content.ReadAsStringAsync());
            (await RunAsync(host, runId)).ShouldNotBeNull().Status.ShouldBe(RunStatus.Canceled);

            return;
        }

        (await host.Services.GetRequiredService<IRunStore>().CompleteRunAsync(
            new RunCompletion
            {
                RunId = runId,
                Status = RunStatus.Failed,
                CompletedAt = DateTimeOffset.UtcNow,
                Error = new RunError { Type = TraconErrorTypes.WorkflowRequestExpired, Message = "The request expired." },
            })).ShouldBeTrue();
    }

    /// <summary>Writes a workflow job under <paramref name="jobId"/> with no row and no record, as only a test does.</summary>
    private static async Task EnqueueByHandAsync(TraconTestHost host, Guid jobId, string workflow, JsonElement payload)
    {
        var now = DateTimeOffset.UtcNow;

        await host.Services.GetRequiredService<IJobStore>().EnqueueAsync(
            new JobRecord
            {
                Id = jobId,
                TenantId = QueuedWorkflowHarness.TenantOf(host),
                HandlerKey = JobHandlerKeys.WorkflowRun,
                TargetName = workflow,
                Status = JobStatus.Pending,
                Payload = payload,
                ScheduledFor = now,
                CreatedAt = now,
            },
            []);
    }

    /// <summary>What an answer could have written: the waiting run's records, the jobs, the workflow runs, the audit entries.</summary>
    private static async Task<(int Records, int Jobs, int Runs, int Entries)> CountAsync(TraconTestHost host, Guid waitingRunId)
        => ((await RecordsAsync(host, waitingRunId)).Count, (await JobsOfAsync(host)).Count, (await WorkflowRunsOfAsync(host)).Count, (await RespondEntriesAsync(host)).Count);

    /// <summary>A record store that is down for one read.</summary>
    private sealed class RecordStoreDownException() : Exception("The record store is down.");
}
