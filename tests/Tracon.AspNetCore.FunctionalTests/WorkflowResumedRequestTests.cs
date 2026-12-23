using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using static Tracon.AspNetCore.FunctionalTests.Infrastructure.WorkflowResponseHarness;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A resume of a waiting run publishes the pending request again in a run of its own, and that run takes the answer: it
/// continues from the checkpoint it was resumed from.
/// </summary>
/// <remarks>
/// The resumed run made no progress, so it had no checkpoint. An answer to it opened a stream, failed there with "has no
/// checkpoint" and kept the claim, so the run it was resumed from could not take another answer either.
/// </remarks>
public sealed class WorkflowResumedRequestTests
{
    [Theory]
    [InlineData(SingleFlow, false)]
    [InlineData(SingleFlow, true)]
    [InlineData(BranchFlow, false)]
    [InlineData(BranchFlow, true)]
    public async Task A_request_a_resume_published_again_takes_an_answer(string workflow, bool queued)
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync();
        var (sourceId, requestId) = await RunToAwaitAsync(host, workflow);
        var resumed = await ResumeAsync(host, sourceId);

        (await RequestsAsync(host, resumed)).ShouldBe([requestId]);

        var answered = queued
            ? await QueueAnswerAsync(host, resumed, requestId)
            : RunIdOf(await FramesAsync(await RespondAsync(host, resumed, new { requestId, approved = true })));

        var run = await host.WaitForTerminalRunAsync(answered);
        run.Status.ShouldBe(RunStatus.Completed, run.Error?.Message);
        (await RecordsAsync(host, resumed)).ShouldHaveSingleItem().Status.ShouldBe(WorkflowResponseStatus.Delivered);

        // One request, one answer: a single-answer workflow refuses another answer on the run it was resumed from.
        using var other = await RespondAsync(host, sourceId, new { requestId, approved = false });
        other.StatusCode.ShouldBe(string.Equals(workflow, SingleFlow, StringComparison.Ordinal) ? HttpStatusCode.Conflict : HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_resumed_run_can_be_resumed_again_and_still_takes_the_answer()
    {
        using var database = new TempSqliteDatabase("resumed-twice");
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync(configureTracon: builder => builder.UseSqlite(database.ConnectionString));
        var (sourceId, requestId) = await RunToAwaitAsync(host, SingleFlow);

        var second = await ResumeAsync(host, await ResumeAsync(host, sourceId));

        using var answer = await RespondAsync(host, second, new { requestId, approved = true });
        (await host.WaitForTerminalRunAsync(RunIdOf(await FramesAsync(answer)))).Status.ShouldBe(RunStatus.Completed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_answer_to_a_waiting_run_without_a_checkpoint_is_refused_and_claims_nothing(bool queued)
    {
        var refusing = false;
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync(configureTracon: builder => builder.Services.ThrowFrom<IWorkflowCheckpointStore>(
            nameof(IWorkflowCheckpointStore.CreateAsync),
            static () => new InvalidOperationException("the checkpoint store is full"),
            when: _ => refusing));
        var (sourceId, requestId) = await RunToAwaitAsync(host, SingleFlow);

        // The resumed run cannot take over the checkpoint, and still waits: the copy is not the run's work.
        refusing = true;
        var resumed = await ResumeAsync(host, sourceId);
        refusing = false;

        using var refused = queued
            ? await PostQueuedAnswerAsync(host, resumed, requestId)
            : await RespondAsync(host, resumed, new { requestId, approved = true });

        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest, await refused.Content.ReadAsStringAsync());
        (await refused.Content.ReadAsStringAsync()).ShouldContain("has no checkpoint");
        (await RecordsAsync(host, resumed)).ShouldBeEmpty();
        (await RespondEntriesAsync(host)).ShouldBeEmpty();
        (await WorkflowRunsAsync(host)).Count.ShouldBe(2, "no run was opened for the refused answer");

        // The run it was resumed from is not blocked, and takes a different answer.
        using var answer = await RespondAsync(host, sourceId, new { requestId, approved = false });
        (await host.WaitForTerminalRunAsync(RunIdOf(await FramesAsync(answer)))).Status.ShouldBe(RunStatus.Completed);
    }

    [Fact]
    public async Task An_answer_that_names_a_checkpoint_the_session_does_not_have_claims_nothing()
    {
        var harness = new WorkflowResponseHarness();
        await using var host = await harness.StartAsync();
        var (sourceId, requestId) = await RunToAwaitAsync(host, SingleFlow);

        using var refused = await RespondAsync(host, sourceId, new { requestId, approved = true, checkpointId = "not-there" });

        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest, await refused.Content.ReadAsStringAsync());
        (await RecordsAsync(host, sourceId)).ShouldBeEmpty();

        using var answer = await RespondAsync(host, sourceId, new { requestId, approved = false });
        (await host.WaitForTerminalRunAsync(RunIdOf(await FramesAsync(answer)))).Status.ShouldBe(RunStatus.Completed);
    }

    private static async Task<Guid> ResumeAsync(TraconTestHost host, Guid runId)
    {
        using var resume = await host.Client.PostAsync(new Uri($"/tracon/api/workflows/runs/{runId}/resume", UriKind.Relative), null);
        var resumed = RunIdOf(await FramesAsync(resume));

        (await host.Services.GetRequiredService<IRunStore>().GetRunAsync(resumed))!.Status.ShouldBe(RunStatus.AwaitingInput);

        return resumed;
    }

    private static async Task<Guid> QueueAnswerAsync(TraconTestHost host, Guid runId, string requestId)
    {
        using var accepted = await PostQueuedAnswerAsync(host, runId, requestId);
        accepted.StatusCode.ShouldBe(HttpStatusCode.Accepted, await accepted.Content.ReadAsStringAsync());

        return (await TraconTestHost.ReadJsonAsync(accepted)).GetProperty("runId").GetGuid();
    }

    private static async Task<HttpResponseMessage> PostQueuedAnswerAsync(TraconTestHost host, Guid runId, string requestId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/tracon/api/workflows/runs/{runId}/respond")
        {
            Content = JsonContent.Create(new { requestId, approved = true }),
        };
        request.Headers.Add("Prefer", "respond-async");

        return await host.Client.SendAsync(request);
    }
}
