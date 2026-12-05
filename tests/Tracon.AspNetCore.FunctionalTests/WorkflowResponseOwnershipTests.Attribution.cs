using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.WorkflowResponseHarness;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// Whose attribution the row of a queued answer carries when two identical answers name one chosen run id: the job's,
/// because the job is what the worker runs under.
/// </summary>
public sealed partial class WorkflowResponseOwnershipTests
{
    /// <summary>
    /// Both answers read the request as unclaimed, so both open the shared row. The second one's open is held until the
    /// first one's job is written, so its user and labels land on the row last; the row must still end with the job's.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Two_identical_answers_under_one_chosen_id_leave_the_row_with_the_jobs_attribution(bool sqlite)
    {
        using var database = sqlite ? new TempSqliteDatabase("response-promote-race") : null;
        var chosen = Guid.NewGuid();
        var meeting = CallGate.MeetingOf(2);
        var lateOpenReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var jobWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync(
            runWorker: false,
            configureTracon: builder =>
            {
                if (database is not null)
                {
                    builder.UseSqlite(database.ConnectionString);
                }

                builder.Services.HoldAfter<IWorkflowResponseStore>(nameof(IWorkflowResponseStore.FindClaimAsync), _ => meeting.ArriveAsync());
                builder.Services.HoldBefore<IRunStore>(
                    nameof(IRunStore.PromoteQueuedRunAsync),
                    arguments => arguments[0] is RunStartInfo { UserId: "bob" } info && info.RunId == chosen,
                    lateOpenReached,
                    jobWritten);
                builder.Services.HoldAfter<IJobStore>(
                    nameof(IJobStore.EnqueueAsync),
                    _ =>
                    {
                        jobWritten.TrySetResult();

                        return Task.CompletedTask;
                    },
                    when: arguments => arguments[0] is JobRecord job && job.Id == chosen);
            });
        var (sourceId, requestId) = await RunToAwaitAsync(host, SingleFlow);
        var request = new WorkflowEnqueueRespondRequest { RunId = sourceId, RequestId = requestId, Approved = true, NewRunId = chosen };

        var answers = await Task.WhenAll(AnswerAsAsync(host, request, "alice"), AnswerAsAsync(host, request, "bob"))
            .WaitAsync(TimeSpan.FromSeconds(30));

        meeting.Arrived.ShouldBeGreaterThanOrEqualTo(2, "both answers read the request as unclaimed");
        lateOpenReached.Task.IsCompleted.ShouldBeTrue("the second answer opened the shared row after the first one's job was written");
        answers.Select(static answer => answer.RunId).Distinct().ShouldHaveSingleItem().ShouldBe(chosen);

        var job = (await WorkflowQueueKit.JobAsync(host, chosen)).ShouldNotBeNull();
        var row = (await WorkflowQueueKit.RunAsync(host, chosen)).ShouldNotBeNull();

        job.Payload.GetProperty("userId").GetString().ShouldBe("alice", "the answer that wrote the job is the one the worker runs for");
        row.Status.ShouldBe(RunStatus.Queued);
        row.UserId.ShouldBe("alice", "the row names the user the job runs for, not the user of the answer that opened it last");
        row.Labels.ShouldNotBeNull().ShouldContainKeyAndValue("who", "alice");
    }

    private static Task<WorkflowQueuedRun> AnswerAsAsync(TraconTestHost host, WorkflowEnqueueRespondRequest request, string user)
        => Task.Run(async () =>
        {
            using var attribution = AmbientRunAttributionScope.Begin(user, new Dictionary<string, string>(StringComparer.Ordinal) { ["who"] = user });

            return await AnswerFromHostAsync(host, request);
        });
}
